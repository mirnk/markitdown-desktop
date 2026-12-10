using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace MarkItDownDesktop
{
    internal static class EngineHost
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private static string EnsureRuntime()
        {
            string home = Program.DataDirectory;
            string runtime = Path.Combine(home, "runtime-" + Program.Version);
            if (Directory.Exists(runtime))
            {
                SyncEngine(runtime);
                return runtime;
            }

            Directory.CreateDirectory(home);
            string stage = Path.Combine(home, "runtime-setup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                using (var archive = new ZipArchive(assembly.GetManifestResourceStream("python.zip"), ZipArchiveMode.Read))
                {
                    archive.ExtractToDirectory(stage);
                }
                Extract(assembly, "pip.whl", stage);
                // A system Python may run this script; keep its directory free of .pyd files
                // from the bundled interpreter, which would otherwise shadow system modules.
                string scripts = Path.Combine(stage, "scripts");
                Directory.CreateDirectory(scripts);
                Extract(assembly, "engine.py", scripts);
                // The isolated embeddable distribution keeps its standard path; make the bundled pip wheel importable.
                string pathFile = Directory.GetFiles(stage, "python*._pth")[0];
                File.AppendAllText(pathFile, Environment.NewLine + "pip.whl" + Environment.NewLine, Utf8);
                Directory.Move(stage, runtime);
                return runtime;
            }
            finally
            {
                if (Directory.Exists(stage))
                    Directory.Delete(stage, true);
            }
        }

        private static void Extract(Assembly assembly, string name, string folder)
        {
            using (var input = assembly.GetManifestResourceStream(name))
            using (var output = File.Create(Path.Combine(folder, name)))
                input.CopyTo(output);
        }

        private static void SyncEngine(string runtime)
        {
            string scripts = Path.Combine(runtime, "scripts");
            Directory.CreateDirectory(scripts);
            string path = Path.Combine(scripts, "engine.py");
            byte[] content;
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("engine.py"))
            using (var data = new MemoryStream())
            {
                resource.CopyTo(data);
                content = data.ToArray();
            }
            if (File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(content))
                return;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, content);
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        internal static Task RunAsync(Dictionary<string, object> request, IProgress<Dictionary<string, object>> progress,
            CancellationToken stop)
        {
            return Task.Run(() =>
            {
                stop.ThrowIfCancellationRequested();
                using (var mutex = new Mutex(false, Program.MutexName("Engine")))
                {
                    try
                    {
                        if (WaitHandle.WaitAny(new WaitHandle[] { stop.WaitHandle, mutex }) == 0)
                            stop.ThrowIfCancellationRequested();
                    }
                    catch (AbandonedMutexException) { /* Acquired from a process that exited. */ }
                    try
                    {
                        stop.ThrowIfCancellationRequested();
                        RunRequest(request, progress, stop);
                    }
                    finally
                    {
                        mutex.ReleaseMutex();
                    }
                }
            });
        }

        private static void RunRequest(Dictionary<string, object> request, IProgress<Dictionary<string, object>> progress,
            CancellationToken stop)
        {
            string runtime = EnsureRuntime();
            string work = Path.Combine(runtime, "work-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                request.Add("work", work);
                request.Add("app", Assembly.GetExecutingAssembly().Location);
                Run(runtime, work, request, progress, stop);
            }
            finally
            {
                try { Directory.Delete(work, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static void Run(string runtime, string work, Dictionary<string, object> request,
            IProgress<Dictionary<string, object>> progress, CancellationToken stop)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(runtime, "python.exe"),
                Arguments = @"-B -X utf8 scripts\engine.py",
                WorkingDirectory = runtime,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Utf8,
                StandardErrorEncoding = Utf8
            };
            start.EnvironmentVariables["NoDefaultCurrentDirectoryInExePath"] = "1";
            using (var process = Process.Start(start))
            using (stop.Register(() =>
            {
                try { File.WriteAllBytes(Path.Combine(work, "stop"), new byte[0]); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }))
            {
                var errors = process.StandardError.ReadToEndAsync();
                using (var input = new StreamWriter(process.StandardInput.BaseStream, Utf8))
                    input.Write(serializer.Serialize(request));
                string line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    if (!String.IsNullOrWhiteSpace(line))
                        progress.Report(serializer.Deserialize<Dictionary<string, object>>(line));
                }
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    string details = errors.GetAwaiter().GetResult().Trim();
                    throw new InvalidOperationException("Не удалось запустить движок преобразования."
                        + (details.Length > 0 ? "\r\n\r\n" + details : ""));
                }
            }
        }

        internal static string ReadText(Dictionary<string, object> message, string key)
        {
            object value;
            return message.TryGetValue(key, out value) ? Convert.ToString(value) : "";
        }
    }
}
