using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;

namespace MarkItDownDesktop
{
    internal static partial class ReleaseUpdate
    {
        internal static int Apply()
        {
            try
            {
                string stage = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string name = Path.GetFileName(stage);
                Guid token;
                if (!name.StartsWith(StagePrefix, StringComparison.Ordinal)
                    || !Guid.TryParseExact(name.Substring(StagePrefix.Length), "N", out token)
                    || !stage.Equals(StagePath(token.ToString("N")), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Папка обновления не распознана.");

                var job = new JavaScriptSerializer().Deserialize<UpdateJob>(File.ReadAllText(Path.Combine(stage, JobFile)));
                Version version;
                if (job == null || !Version.TryParse(job.Version, out version) || version <= Version.Parse(Program.Version)
                    || String.IsNullOrEmpty(job.Sha256) || !DigestPattern.IsMatch(job.Sha256)
                    || String.IsNullOrEmpty(job.Target) || !Path.IsPathRooted(job.Target))
                    throw new InvalidDataException("Задание обновления повреждено.");

                string target = Path.GetFullPath(job.Target);
                string source = Path.Combine(stage, Payload);
                using (var stream = File.OpenRead(source))
                using (var sha = SHA256.Create())
                {
                    if (stream.Length != job.Length || Hex(sha.ComputeHash(stream)) != job.Sha256
                        || FileVersion(source) != version)
                        throw new InvalidDataException("Не удалось повторно проверить файл обновления.");
                }

                WaitForParent(job, target);
                string appFolder = Path.GetDirectoryName(target);
                string data = Program.DataDirectoryFor(appFolder);
                string portableBackup = null;
                using (var window = new Mutex(false, Program.MutexName("Window", data)))
                using (var engine = new Mutex(false, Program.MutexName("Engine", data)))
                {
                    Acquire(window, "Закройте окно MarkItDown Desktop и попробуйте ещё раз.");
                    try
                    {
                        Acquire(engine, "Завершите преобразование файлов и попробуйте ещё раз.");
                        try
                        {
                            if (FileVersion(target) != Version.Parse(Program.Version))
                                throw new IOException("Версия файла программы изменилась во время загрузки. Откройте программу снова.");
                            WaitForWritable(target);
                            if (Program.Portable)
                            {
                                string backups = Path.Combine(data, "updates");
                                Directory.CreateDirectory(backups);
                                portableBackup = Path.Combine(backups, "previous-portable.exe");
                                File.Copy(target, portableBackup, true);
                                ReplaceExecutable(source, target);
                            }
                            else
                            {
                                using (var installer = Process.Start(new ProcessStartInfo
                                {
                                    FileName = source, WorkingDirectory = stage, UseShellExecute = false,
                                    Arguments = "/SP- /SILENT /NORESTART /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS /DIR=\""
                                        + appFolder.TrimEnd(Path.DirectorySeparatorChar) + "\""
                                }))
                                {
                                    installer.WaitForExit();
                                    if (installer.ExitCode != 0 || FileVersion(target) != version)
                                        throw new IOException("Установщик не завершил обновление. Код " + installer.ExitCode + ".");
                                }
                            }
                        }
                        finally { engine.ReleaseMutex(); }
                    }
                    finally { window.ReleaseMutex(); }
                }

                try
                {
                    using (Process.Start(new ProcessStartInfo
                    {
                        FileName = target, WorkingDirectory = appFolder, UseShellExecute = false,
                        Arguments = "--finish-update " + token.ToString("N")
                    })) { }
                }
                catch
                {
                    if (portableBackup != null)
                        ReplaceExecutable(portableBackup, target);
                    throw;
                }
                return 0;
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "Обновление MarkItDown Desktop", MessageBoxButton.OK, MessageBoxImage.Warning);
                return 1;
            }
        }

        private static Version FileVersion(string path)
        {
            var version = FileVersionInfo.GetVersionInfo(path);
            return new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart);
        }

        private static void WaitForParent(UpdateJob job, string target)
        {
            Process parent;
            try { parent = Process.GetProcessById(job.ParentId); }
            catch (ArgumentException) { return; }
            using (parent)
            {
                try
                {
                    if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != job.ParentStarted)
                        return;
                    if (!target.Equals(parent.MainModule.FileName, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Исходный процесс обновления не совпадает с файлом программы.");
                    if (!parent.WaitForExit(30000))
                        throw new IOException("MarkItDown Desktop ещё работает. Закройте его и повторите обновление.");
                }
                catch (InvalidOperationException) { if (!parent.HasExited) throw; }
                catch (Win32Exception) { if (!parent.HasExited) throw; }
            }
        }

        private static void Acquire(Mutex mutex, string message)
        {
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(45)))
                    throw new IOException(message);
            }
            catch (AbandonedMutexException) { /* Acquired from a process that exited. */ }
        }

        private static void WaitForWritable(string target)
        {
            var wait = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    using (File.Open(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    return;
                }
                catch (IOException)
                {
                    if (wait.Elapsed >= TimeSpan.FromSeconds(20))
                        throw new IOException("Файл программы занят. Дождитесь окончания преобразования и повторите обновление.");
                    Thread.Sleep(250);
                }
            }
        }

        private static void ReplaceExecutable(string source, string target)
        {
            string staged = target + "." + Guid.NewGuid().ToString("N") + ".update";
            try
            {
                File.Copy(source, staged);
                using (var stream = File.Open(staged, FileMode.Open, FileAccess.Write, FileShare.None))
                    stream.Flush(true);
                if (!MoveFileEx(staged, target, 0x9)) // MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { File.Delete(staged); }
        }

        internal static void Finish(string identifier)
        {
            Guid token;
            if (!Guid.TryParseExact(identifier, "N", out token))
                return;
            string stage = StagePath(token.ToString("N"));
            Task.Run(() =>
            {
                for (int attempt = 0; attempt < 12 && Directory.Exists(stage); attempt++)
                {
                    CleanStage(stage);
                    Thread.Sleep(250);
                }
            });
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string existing, string replacement, int flags);
    }
}
