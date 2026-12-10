import codecs
import contextlib
from dataclasses import dataclass
from importlib.metadata import PackageNotFoundError, distribution, entry_points, version
import json
import mimetypes
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import uuid
import winreg
import zipfile


MARKITDOWN_VERSION = "0.1.10"
RUNTIME = Path(__file__).resolve().parent.parent
PACKAGES = RUNTIME / "packages"
PIP_WHEEL = RUNTIME / "pip.whl"
PYTHON = Path(sys.executable)
OFFICE_EXTRAS = {
    ".docx": "docx",
    ".pdf": "pdf",
    ".pptx": "pptx",
    ".xlsx": "xlsx",
    ".xlsm": "xlsx",
    ".xls": "xls",
    ".msg": "outlook",
}
AUDIO_TYPES = {".wav", ".mp3", ".m4a", ".mp4"}
OCR_IMAGES = {".bmp", ".jpeg", ".jpg", ".png", ".tif", ".tiff"}
CLOUD_EXTRAS = {"docintel": "az-doc-intel", "content": "az-content-understanding"}
KNOWN_EXTRAS = set(OFFICE_EXTRAS.values()) | set(CLOUD_EXTRAS.values()) | {
    "audio-transcription"
}


class EngineError(Exception):
    pass


class Stopped(Exception):
    pass


def emit(event, **fields):
    print(json.dumps({"event": event, **fields}), flush=True)


def error_text(error, options):
    message = str(error) or type(error).__name__
    secret = options.get("key") or os.environ.get("AZURE_API_KEY")
    if secret:
        message = message.replace(secret, "••••")
    return message[:4500]


def run_command(arguments, *, request=None, timeout, env=None, stop=None):
    command = [str(arg) for arg in arguments]
    deadline = time.monotonic() + timeout
    data = json.dumps(request) if request is not None else ""
    with subprocess.Popen(
        command,
        cwd=RUNTIME,
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        encoding="utf-8",
        errors="replace",
        creationflags=subprocess.CREATE_NO_WINDOW,
        env=env,
    ) as process:
        try:
            while True:
                check_stop(stop)
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise subprocess.TimeoutExpired(command, timeout)
                try:
                    stdout, stderr = process.communicate(data, timeout=min(remaining, 0.35))
                    return subprocess.CompletedProcess(command, process.returncode, stdout, stderr)
                except subprocess.TimeoutExpired:
                    data = None
        except BaseException:
            process.kill()
            process.communicate()
            raise


def check_stop(stop):
    if stop is not None and stop.exists():
        raise Stopped()


def installed_pythons(stop):
    paths = []
    python = shutil.which("python.exe")
    if python and "windowsapps" not in (part.lower() for part in Path(python).parts):
        paths.append(Path(python))

    launcher = shutil.which("py.exe")
    if launcher:
        try:
            result = run_command([launcher, "-0p"], timeout=8, stop=stop)
            for line in result.stdout.splitlines():
                match = re.match(r"\s+-\S*3\.\d+\S*\s+\*?\s*(.+?\.exe)\s*$", line, re.I)
                if match:
                    paths.append(Path(match[1]))
        except (OSError, subprocess.TimeoutExpired):
            pass

    # CPython installers also register installations which were omitted from PATH.
    for root in (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE):
        for view in (winreg.KEY_WOW64_64KEY, winreg.KEY_WOW64_32KEY):
            try:
                with winreg.OpenKey(root, r"Software\Python\PythonCore", access=winreg.KEY_READ | view) as key:
                    for index in range(winreg.QueryInfoKey(key)[0]):
                        tag = winreg.EnumKey(key, index)
                        if not tag.startswith("3."):
                            continue
                        try:
                            with winreg.OpenKey(key, tag + r"\InstallPath") as record:
                                location, _ = winreg.QueryValueEx(record, "ExecutablePath")
                                paths.append(Path(location))
                        except OSError:
                            continue
            except OSError:
                continue
    return [path for path in dict.fromkeys(paths) if path != PYTHON and path.is_file()]


def call_worker(python, package_folder, request, timeout, stop):
    env = os.environ.copy()
    for key in ("PYTHONHOME", "PYTHONPATH", "PYTHONSTARTUP"):
        env.pop(key, None)
    result = run_command(
        [python, "-B", "-X", "utf8", __file__, "--worker", package_folder or ""],
        request=request,
        timeout=timeout,
        env=env,
        stop=stop,
    )
    if result.returncode:
        raise EngineError(result.stderr.strip() or f"Python завершился с кодом {result.returncode}.")
    try:
        return json.loads(result.stdout)
    except ValueError as error:
        raise EngineError("Движок не вернул результат обработки.") from error


def probe(python, package_folder, stop):
    try:
        result = call_worker(python, package_folder, {"action": "probe"},
                             timeout=60 if package_folder else 25, stop=stop)
    except (OSError, EngineError, subprocess.TimeoutExpired):
        return None
    if not result.get("version"):
        return None
    return result | {"python": python, "folder": package_folder}


def probe_worker():
    if not (3, 10) <= sys.version_info[:2] < (3, 15):
        return {}
    # Use the same PEP 508/440 parser as pip for both the system and private runtimes.
    sys.path.append(str(PIP_WHEEL))
    from pip._vendor.packaging.requirements import Requirement
    from pip._vendor.packaging.version import Version

    try:
        package = distribution("markitdown")
        if Version(package.version) < Version("0.1.3"):
            return {}
        from markitdown import MarkItDown

        if not callable(MarkItDown):
            return {}
    except (PackageNotFoundError, ImportError, OSError):
        return {}

    requirements = [Requirement(item) for item in package.requires or ()]

    def available(extra):
        for requirement in requirements:
            if requirement.marker and not requirement.marker.evaluate({"extra": extra}):
                continue
            try:
                if not requirement.specifier.contains(version(requirement.name), prereleases=True):
                    return False
            except PackageNotFoundError:
                return False
        return True

    if not available(""):
        return {}
    extras = {
        extra for extra in package.metadata.get_all("Provides-Extra") or ()
        if extra in KNOWN_EXTRAS and available(extra)
    }
    if "audio-transcription" in extras:
        try:
            import pydub  # noqa: F401
            import speech_recognition  # noqa: F401
        except ImportError:
            extras.remove("audio-transcription")

    return {
        "version": package.version,
        "extras": sorted(extras),
        "plugins": sorted(point.name for point in entry_points(group="markitdown.plugin")),
    }


def read_active(packages):
    try:
        state = json.loads((packages / "active.json").read_text(encoding="utf-8"))
        name = state["folder"]
        if re.fullmatch(r"set-[0-9a-f]{32}", name):
            return packages / name, KNOWN_EXTRAS.intersection(state["extras"])
    except (OSError, ValueError, TypeError, KeyError):
        pass
    return None, set()


class Backends:
    def __init__(self, stop):
        self.stop = stop
        self.system = [result for path in installed_pythons(stop) if (result := probe(path, None, stop))]
        self.private_folder, self.private_extras = read_active(PACKAGES)
        self.private = probe(PYTHON, self.private_folder, stop) if self.private_folder else None
        self.previous = []
        runtime_version = re.compile(r"runtime-(\d+)\.(\d+)\.(\d+)")
        older = [(tuple(map(int, match.groups())), folder) for folder in RUNTIME.parent.iterdir()
                 if folder != RUNTIME and (match := runtime_version.fullmatch(folder.name))]
        bundled_abi = f"python{sys.version_info.major}{sys.version_info.minor}._pth"
        for _, folder in sorted(older, reverse=True):
            if not (folder / bundled_abi).is_file():
                continue
            previous, _ = read_active(folder / "packages")
            if previous and previous.is_dir():
                candidate = probe(PYTHON, previous, stop)
                if candidate:
                    self.previous.append(candidate)
                    if len(self.previous) == 3:
                        break
        self.failed_installs = {}

    def candidates(self):
        return self.system + ([self.private] if self.private else []) + self.previous

    def available(self, extras):
        return next((candidate for candidate in self.candidates() if extras.issubset(candidate["extras"])), None)

    def select(self, extras, plugins=False):
        if plugins:
            candidates = [candidate for candidate in self.candidates() if candidate["plugins"]]
            if not candidates:
                raise EngineError("Плагины MarkItDown не найдены. Установите нужный плагин в Python "
                                  "или снимите отметку «Использовать установленные плагины».")
            # A third-party plugin can handle a format even without the corresponding built-in extra.
            return next((item for item in candidates if extras.issubset(item["extras"])), candidates[0])

        available = self.available(extras)
        if available:
            return available

        requested = frozenset(extras | self.private_extras)
        if requested in self.failed_installs:
            raise EngineError(self.failed_installs[requested])
        try:
            return self.install(requested)
        except (OSError, EngineError, subprocess.TimeoutExpired) as error:
            if isinstance(error, subprocess.TimeoutExpired):
                message = "Установка MarkItDown заняла слишком много времени."
            else:
                message = str(error)
            self.failed_installs[requested] = message
            raise EngineError(message) from error

    def install(self, extras):
        description = ", ".join(sorted(extras))
        emit("status", text=f"Установка дополнений: {description}…" if description
             else "Загрузка и установка MarkItDown из PyPI…")
        spec = "markitdown"
        if extras:
            spec += "[" + ",".join(sorted(extras)) + "]"
        specs = [f"{spec}=={MARKITDOWN_VERSION}"]
        if "audio-transcription" in extras:
            specs.append("audioop-lts; python_version >= '3.13'")

        PACKAGES.mkdir(exist_ok=True)
        token = uuid.uuid4().hex
        stage = PACKAGES / ("pending-" + token)
        target = PACKAGES / ("set-" + token)
        state_file = PACKAGES / ("active-" + token + ".tmp")
        env = {key: value for key, value in os.environ.items() if not key.upper().startswith("PIP_")}
        env["PIP_CONFIG_FILE"] = os.devnull
        try:
            result = run_command(
                [PYTHON, "-B", "-X", "utf8", "-m", "pip", "install", "--no-input",
                 "--disable-pip-version-check", "--only-binary=:all:", "--no-compile",
                 "--cache-dir", PACKAGES / "pip-cache",
                 "--index-url", "https://pypi.org/simple", "--timeout", "20", "--retries", "2",
                 "--target", stage, *specs],
                timeout=600,
                env=env,
                stop=self.stop,
            )
            if result.returncode:
                details = (result.stderr.strip() or result.stdout.strip())[-3500:]
                raise EngineError("Не удалось установить MarkItDown из PyPI. "
                                  f"Проверьте подключение к интернету.\n\n{details}")
            candidate = probe(PYTHON, stage, self.stop)
            if not candidate or not extras.issubset(candidate["extras"]):
                missing = ", ".join(sorted(extras.difference(candidate["extras"]))) if candidate else ""
                raise EngineError("Не удалось проверить установленный MarkItDown."
                                  + (f" Отсутствуют дополнения: {missing}." if missing else ""))

            stage.rename(target)
            state = {"folder": target.name, "extras": sorted(extras)}
            state_file.write_text(json.dumps(state), encoding="utf-8")
            os.replace(state_file, PACKAGES / "active.json")
        except Exception:
            shutil.rmtree(target, ignore_errors=True)
            raise
        finally:
            state_file.unlink(missing_ok=True)
            shutil.rmtree(stage, ignore_errors=True)

        old_folder = self.private_folder
        self.private_folder, self.private_extras = target, set(extras)
        self.private = candidate | {"folder": target}
        if old_folder:
            shutil.rmtree(old_folder, ignore_errors=True)
        return self.private


def input_types(path, options):
    if options["extension"]:
        return {options["extension"]}
    if options["mime"]:
        guessed = mimetypes.guess_all_extensions(options["mime"], strict=False)
        if guessed:
            return set(guessed)
    return {path.suffix.lower()}


def required_extras(path, options):
    if options["mode"] in CLOUD_EXTRAS:
        return {CLOUD_EXTRAS[options["mode"]]}

    extensions = input_types(path, options)
    if ".zip" in extensions:
        try:
            with zipfile.ZipFile(path) as archive:
                archive_types = {Path(item).suffix.lower() for item in archive.namelist()}
                extensions.update(archive_types)
                if ".zip" in archive_types:
                    extensions.update(OFFICE_EXTRAS)
        except zipfile.BadZipFile:
            pass  # Let MarkItDown report an invalid archive or detect the actual format.

    extras = {OFFICE_EXTRAS[ext] for ext in extensions if ext in OFFICE_EXTRAS}
    if options["audio"] and extensions & AUDIO_TYPES:
        if extensions & (AUDIO_TYPES - {".wav"}):
            if not all(shutil.which(exe) for exe in ("ffmpeg.exe", "ffprobe.exe")):
                raise EngineError("Для расшифровки MP3, M4A и MP4 нужны ffmpeg и ffprobe в PATH. "
                                  "Для WAV они не требуются.")
        extras.add("audio-transcription")
    return extras


def output_path(path, output_folder):
    folder = Path(output_folder) if output_folder else path.parent
    return folder / (path.stem + ".md")


@contextlib.contextmanager
def staged_markdown(markdown_path, folder, stop):
    temp = None
    try:
        with tempfile.NamedTemporaryFile(
            dir=folder, prefix=".markitdown-", suffix=".tmp", delete=False,
        ) as file:
            temp = Path(file.name)
            with markdown_path.open("rb") as source:
                while chunk := source.read(1024 * 1024):
                    check_stop(stop)
                    file.write(chunk)
            file.flush()
            os.fsync(file.fileno())
        yield temp
    finally:
        if temp is not None:
            temp.unlink(missing_ok=True)


def save_markdown(markdown_path, path, skip, stop):
    folder = path.parent
    stem = path.stem
    with staged_markdown(markdown_path, folder, stop) as temp:
        number = 1
        while True:
            check_stop(stop)
            name = stem if number == 1 else f"{stem} ({number})"
            target = folder / (name + ".md")
            try:
                # Windows rename is atomic within this folder and never replaces an existing file.
                temp.rename(target)
                return {"output": str(target)}
            except FileExistsError:
                if skip:
                    return {"skipped": str(target)}
                number += 1


def cloud_result(path, stream_info, options):
    from azure.core.credentials import AzureKeyCredential

    key = options["key"] or os.environ.get("AZURE_API_KEY")
    arguments = {
        "endpoint": options["endpoint"],
        "credential": AzureKeyCredential(key) if key else None,
    }
    if options["mode"] == "docintel":
        from markitdown.converters import DocumentIntelligenceConverter

        converter = DocumentIntelligenceConverter(**arguments)
    else:
        from markitdown.converters import ContentUnderstandingConverter

        converter = ContentUnderstandingConverter(**arguments, analyzer_id=options["analyzer"] or None)
    with path.open("rb") as file:
        if not converter.accepts(file, stream_info):
            raise EngineError("Выбранный сервис Azure не поддерживает этот тип файла.")
        return converter.convert(file, stream_info)


def convert_worker(request):
    from markitdown import (
        FileConversionException, MarkItDown, MissingDependencyException, StreamInfo,
        UnsupportedFormatException,
    )
    from markitdown.converters import AudioConverter

    path = Path(request["file"])
    options = request["options"]
    stream_info = StreamInfo(
        extension=options["extension"] or path.suffix.lower() or None,
        mimetype=options["mime"] or None,
        charset=options["charset"] or None,
    )

    class LocalMarkItDown(MarkItDown):
        def register_converter(self, converter, **kwargs):
            if options["audio"] or not isinstance(converter, AudioConverter):
                super().register_converter(converter, **kwargs)

    try:
        if options["mode"] == "local":
            result = LocalMarkItDown(enable_plugins=options["plugins"]).convert_local(
                path, stream_info=stream_info, keep_data_uris=options["keep_data"],
                language=options["language"],
            )
        else:
            if not stream_info.mimetype:
                mime, _ = mimetypes.guess_type("file" + (stream_info.extension or ""), strict=False)
                stream_info = stream_info.copy_and_update(mimetype=mime)
            result = cloud_result(path, stream_info, options)
    except UnsupportedFormatException:
        if input_types(path, options) & AUDIO_TYPES and not options["audio"]:
            return {"error": "Для аудио включите «Расшифровывать аудио» в расширенных настройках."}
        return {"error": "MarkItDown не распознал формат файла или не поддерживает его."}
    except FileConversionException as error:
        missing = set()
        for attempt in error.attempts or ():
            if attempt.exc_info and isinstance(attempt.exc_info[1], MissingDependencyException):
                missing.update(re.findall(r"\[([a-z-]+)\]", str(attempt.exc_info[1])))
        return {"error": error_text(error, options), "missing": sorted(missing & KNOWN_EXTRAS)}

    markdown = result.markdown
    if not markdown.strip():
        note = "В файле не найден текст для сохранения."
        if options["mode"] == "local" and ".pdf" in input_types(path, options):
            note += " Для сканов выберите «OCR Windows» в расширенном режиме."
        return {"empty": note}
    Path(request["markdown_path"]).write_text(markdown, encoding="utf-8", newline="\n")
    return {"written": True}


def run_worker():
    request = json.load(sys.stdin)
    package_folder = sys.argv[2]
    if package_folder:
        sys.path.insert(0, package_folder)
    try:
        with contextlib.redirect_stdout(sys.stderr):
            result = probe_worker() if request["action"] == "probe" else convert_worker(request)
    except Exception as error:
        result = {"error": error_text(error, request.get("options", {}))}
    print(json.dumps(result), flush=True)


def report_backend(candidate):
    emit("engine", version=candidate["version"], private=bool(candidate["folder"]))


def run_ocr(app, path, options, markdown_path, stop):
    result = run_command(
        [app, "--ocr-worker"],
        request={"file": str(path), "language": options["language"], "markdown_path": str(markdown_path)},
        stop=stop,
        timeout=600,
    )
    if result.returncode:
        raise EngineError("Не удалось запустить OCR Windows. Проверьте, установлен ли язык распознавания.")
    try:
        return json.loads(result.stdout)
    except ValueError as error:
        raise EngineError("OCR Windows не вернул результат обработки.") from error


@dataclass
class Job:
    path: Path
    output: Path
    options: dict
    extras: set
    result: dict | None
    plan: tuple | None


def make_jobs(files, output_folder, options, stop, update, auto_ocr):
    jobs = []
    for file in files:
        check_stop(stop)
        path = Path(file)
        output = output_path(path, output_folder)
        job_options = options
        if auto_ocr and path.suffix.lower() in OCR_IMAGES:
            job_options = options | {"mode": "ocr"}
        extras, result, plan = set(), None, None
        try:
            if not path.is_file():
                raise EngineError("Исходный файл не найден или недоступен.")
            if update is not None:
                plan, result = update.plan(path)
            elif options["skip"] and output.exists():
                result = {"skipped": str(output)}
            if result is None and job_options["mode"] != "ocr":
                extras = required_extras(path, job_options)
        except (EngineError, OSError, ValueError) as error:
            result = {"error": error_text(error, options)}
        jobs.append(Job(path, output, job_options, extras, result, plan))
    return jobs


def run():
    request = json.load(sys.stdin)
    action = request["action"]
    options = dict(mode="local", endpoint="", key="", analyzer="", extension="", mime="", charset="",
                   language="ru-RU", audio=False, keep_data=False, plugins=False, skip=False)
    options.update(request.get("options", {}))
    work = Path(request["work"])
    stop = work / "stop"
    try:
        check_stop(stop)
        if options.get("charset"):
            try:
                options["charset"] = codecs.lookup(options["charset"]).name
            except LookupError as error:
                raise EngineError("Неизвестная кодировка. Пример: windows-1251 или utf-8.") from error

        if action != "convert":
            emit("status", text="Проверяем установленный MarkItDown…")
            backends = Backends(stop)
            candidate = backends.select(set()) if action == "prepare" else backends.available(set())
            if candidate:
                report_backend(candidate)
            else:
                emit("engine_missing")
            if action == "plugins":
                names = sorted({plugin for source in backends.candidates() for plugin in source["plugins"]})
                emit("plugins", text="\n".join(names))
            return

        auto_ocr = request.get("auto_ocr", False)
        update = None
        if source := request.get("update_source"):
            # The bundled Python uses a closed path list, even for the directory of this script.
            sys.path.insert(0, str(Path(__file__).parent))
            from folder_update import FolderUpdate

            emit("status", text="Проверяем, какие файлы изменились…")
            update = FolderUpdate(source, request["output"], RUNTIME.parent, lambda: check_stop(stop))
        jobs = make_jobs(request["files"], request["output"], options, stop, update, auto_ocr)
        backends = None
        if any(job.result is None and job.options["mode"] != "ocr" for job in jobs):
            emit("status", text="Проверяем установленный MarkItDown…")
            backends = Backends(stop)
        if backends and not options["plugins"]:
            pending = {frozenset(job.extras) for job in jobs if job.result is None
                       and job.options["mode"] != "ocr" and not backends.available(job.extras)}
            if len(pending) > 1:
                try:
                    backends.select(set().union(*pending))
                except EngineError:
                    pass  # Try the individual formats if a shared installation failed.

        current = None
        markdown = work / "content.md"
        for index, item in enumerate(jobs):
            check_stop(stop)
            if item.result is not None:
                emit("file", index=index, **item.result)
                continue
            path, extras, job_options = item.path, item.extras, item.options
            emit("start", index=index, text=f"Обработка · {path.name}")
            job = {"action": "convert", "file": str(path), "markdown_path": str(markdown), "options": job_options}
            try:
                if job_options["mode"] == "ocr":
                    result = run_ocr(request["app"], path, job_options, markdown, stop)
                else:
                    candidate = backends.select(extras, job_options["plugins"])
                    if current != candidate:
                        report_backend(candidate)
                        current = candidate
                    result = call_worker(candidate["python"], candidate["folder"], job, 600, stop)
                    missing = set(result.get("missing", [])) - extras
                    if missing and job_options["mode"] == "local" and not job_options["plugins"]:
                        candidate = backends.select(extras | missing)
                        report_backend(candidate)
                        current = candidate
                        result = call_worker(candidate["python"], candidate["folder"], job, 600, stop)
                    if result.get("empty") and (auto_ocr or request.get("ocr_fallback")) and path.suffix.lower() == ".pdf":
                        emit("status", text=f"Распознаём скан · {path.name}")
                        result = run_ocr(request["app"], path, job_options, markdown, stop)
                if result.get("written"):
                    if update is not None:
                        result = update.commit(path, item.plan, markdown,
                                               lambda source, folder: staged_markdown(source, folder, stop))
                    else:
                        result = save_markdown(markdown, item.output, job_options["skip"], stop)
            except Stopped:
                raise
            except subprocess.TimeoutExpired:
                result = {"error": "Превышено время ожидания преобразования (10 минут)."}
            except Exception as error:
                result = {"error": error_text(error, options)}
            finally:
                markdown.unlink(missing_ok=True)
            emit("file", index=index, **result)
    except Stopped:
        emit("stopped")
    except Exception as error:
        emit("error", text=error_text(error, options))


if __name__ == "__main__":
    if len(sys.argv) > 1 and sys.argv[1] == "--worker":
        run_worker()
    else:
        run()
