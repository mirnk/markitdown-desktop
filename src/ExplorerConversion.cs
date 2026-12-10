using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace MarkItDownDesktop
{
    internal static class ExplorerConversion
    {
        private static readonly HashSet<string> Formats = ReadFormats();

        internal static int Run(string[] inputs)
        {
            try
            {
                ConvertAsync(inputs).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception error)
            {
                ShowError(error);
                return 1;
            }
        }

        private static void ShowError(Exception error)
        {
            MessageBox.Show(error.Message, Program.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private static async Task ConvertAsync(IEnumerable<string> inputs)
        {
            string[] files = await Task.Run(() => CollectFiles(inputs, null, CancellationToken.None)).ConfigureAwait(false);
            if (files.Length == 0)
                throw new ArgumentException("Выберите поддерживаемые документы, изображения или папки с ними.");
            var request = new Dictionary<string, object>
            {
                { "action", "convert" },
                { "files", files },
                { "output", "" },
                { "auto_ocr", true },
                { "options", new Dictionary<string, object> { { "language", "" } } }
            };
            var result = new ConversionResult(files);
            await EngineHost.RunAsync(request, result, CancellationToken.None).ConfigureAwait(false);
            if (!String.IsNullOrEmpty(result.Error))
                throw new InvalidOperationException(result.Error);
            if (result.Failures.Count > 0)
            {
                string details = String.Join("\r\n\r\n", result.Failures.Take(5));
                if (result.Failures.Count > 5)
                    details += "\r\n\r\nДругих ошибок: " + (result.Failures.Count - 5);
                throw new InvalidOperationException(details);
            }
        }

        internal static string[] CollectFiles(IEnumerable<string> inputs, string excludedDirectory, CancellationToken stop)
        {
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>(inputs.Select(Path.GetFullPath));
            char[] separators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            string exclude = excludedDirectory == null ? null : Path.GetFullPath(excludedDirectory).TrimEnd(separators);
            while (pending.Count != 0)
            {
                stop.ThrowIfCancellationRequested();
                string path = pending.Pop();
                if (File.Exists(path))
                {
                    if (Formats.Contains(Path.GetExtension(path)))
                        files.Add(path);
                    continue;
                }
                if (!Directory.Exists(path) || !visited.Add(path)
                    || (exclude != null && path.TrimEnd(separators).Equals(exclude, StringComparison.OrdinalIgnoreCase))
                    || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    continue;
                foreach (string child in Directory.EnumerateFileSystemEntries(path))
                {
                    stop.ThrowIfCancellationRequested();
                    pending.Push(child);
                }
            }
            return files.OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        private static HashSet<string> ReadFormats()
        {
            var formats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("explorer-formats.txt")))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                    formats.Add(line.Trim());
            }
            return formats;
        }

        private sealed class ConversionResult : IProgress<Dictionary<string, object>>
        {
            private readonly string[] files;
            internal readonly List<string> Failures = new List<string>();
            internal string Error;

            internal ConversionResult(string[] files)
            {
                this.files = files;
            }

            public void Report(Dictionary<string, object> message)
            {
                switch (EngineHost.ReadText(message, "event"))
                {
                    case "file":
                        if (!message.ContainsKey("output"))
                        {
                            int index = (int)message["index"];
                            string detail = EngineHost.ReadText(message, message.ContainsKey("empty") ? "empty" : "error");
                            Failures.Add(Path.GetFileName(files[index]) + "\r\n" + detail);
                        }
                        break;
                    case "error":
                        Error = EngineHost.ReadText(message, "text");
                        break;
                }
            }
        }
    }
}
