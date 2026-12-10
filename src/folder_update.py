import hashlib
import json
import os
from pathlib import Path
import tempfile


def fingerprint(path, check):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        while chunk := stream.read(1024 * 1024):
            check()
            digest.update(chunk)
    return digest.hexdigest()


class FolderUpdate:
    def __init__(self, source, output, data, check):
        self.source = Path(source).resolve(strict=True)
        self.output = Path(output).resolve(strict=True)
        self.check = check
        if not self.source.is_dir() or not self.output.is_dir():
            raise ValueError("Выберите существующие папки для исходников и Markdown.")
        name = "\n".join(os.path.normcase(str(path)) for path in (self.source, self.output))
        directory = Path(data) / "folder-updates"
        directory.mkdir(parents=True, exist_ok=True)
        self.manifest = directory / (hashlib.sha256(name.encode("utf-8")).hexdigest() + ".json")
        try:
            self.state = json.loads(self.manifest.read_text(encoding="utf-8"))
            if self.state["version"] != 1 or not isinstance(self.state["entries"], dict):
                raise ValueError()
        except FileNotFoundError:
            self.state = {"version": 1, "entries": {}}
        except (ValueError, KeyError, TypeError) as error:
            raise ValueError("Журнал обновления папки повреждён. Выберите другую папку результата.") from error
        self.recover()

    def target(self, relative):
        relative = Path(relative)
        path = self.output / relative
        if (relative.anchor or ".." in relative.parts or relative.suffix.lower() != ".md"
                or not path.resolve().is_relative_to(self.output)):
            raise ValueError("Путь результата в журнале выходит за пределы папки Markdown.")
        return path

    def save_state(self, state):
        temporary = None
        try:
            with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=self.manifest.parent,
                                             prefix=".sync-", suffix=".tmp", delete=False) as handle:
                temporary = Path(handle.name)
                json.dump(state, handle, ensure_ascii=False)
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(temporary, self.manifest)
            self.state = state
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)

    def finish(self, committed):
        pending = self.state["pending"]
        entries = self.state["entries"].copy()
        if committed:
            entries[pending["source"]] = pending["record"]
        self.save_state({"version": 1, "entries": entries})

    def recover(self):
        if pending := self.state.get("pending"):
            record = pending["record"]
            target = self.target(record["output"])
            self.finish(target.is_file() and fingerprint(target, self.check) == record["markdown"])

    def plan(self, path):
        self.check()
        relative = path.resolve(strict=True).relative_to(self.source)
        key = relative.as_posix().casefold()
        current = fingerprint(path, self.check)
        previous = self.state["entries"].get(key)
        if previous:
            target = self.target(previous["output"])
            if target.is_file() and current == previous["input"]:
                return None, {"unchanged": str(target)}
            if os.path.lexists(target) and not self.matches(target, previous["markdown"]):
                return None, {"conflict": str(target)}
        else:
            target = self.target(relative.with_suffix(".md"))
        return (relative, key, current, previous, target), None

    def matches(self, path, digest):
        return path.is_file() and not path.is_symlink() and fingerprint(path, self.check) == digest

    def commit(self, path, plan, markdown, stage):
        self.recover()
        _, key, current, previous, target = plan
        if fingerprint(path, self.check) != current:
            return {"error": "Исходник изменился во время обработки. Запустите обновление ещё раз."}
        target = self.target(target.relative_to(self.output))
        target.parent.mkdir(parents=True, exist_ok=True)
        digest = fingerprint(markdown, self.check)
        with stage(markdown, target.parent) as staged:
            index = 1
            while True:
                self.check()
                candidate = target if index == 1 else target.with_name(f"{target.stem} ({index}).md")
                if previous:
                    replace = os.path.lexists(candidate)
                    if replace and not self.matches(candidate, previous["markdown"]):
                        return {"conflict": str(candidate)}
                else:
                    replace = False
                    if os.path.lexists(candidate):
                        index += 1
                        continue

                record = {"input": current, "markdown": digest, "output": candidate.relative_to(self.output).as_posix()}
                self.save_state(self.state | {"pending": {"source": key, "record": record}})
                try:
                    if replace:
                        if not self.matches(candidate, previous["markdown"]):
                            self.finish(False)
                            return {"conflict": str(candidate)}
                        os.replace(staged, candidate)
                    else:
                        staged.rename(candidate)
                except FileExistsError:
                    self.finish(False)
                    if previous:
                        return {"conflict": str(candidate)}
                    index += 1
                    continue
                except OSError:
                    self.finish(False)
                    raise
                self.finish(True)
                return {"output": str(candidate)}
