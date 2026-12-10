using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace MarkItDownDesktop
{
    internal static class ExplorerConversion
    {
        internal static int Run(string[] args)
        {
            try
            {
                if (args.Length != 2)
                    throw new ArgumentException("Выберите один исходный файл.");
                ConvertAsync(args[1]).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, Program.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return 1;
            }
        }

        internal static async Task<string> ConvertAsync(string input)
        {
            string source = Path.GetFullPath(input);
            string extension = Path.GetExtension(source);
            if (!Supports(extension))
                throw new ArgumentException("Преобразование через Проводник недоступно для этого типа файла.");
            if (!File.Exists(source))
                throw new FileNotFoundException("Исходный файл не найден или недоступен.");

            var request = new Dictionary<string, object>
            {
                { "action", "convert" },
                { "files", new[] { source } },
                { "output", "" },
                { "ocr_fallback", extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) },
                { "options", new Dictionary<string, object>
                    {
                        { "mode", WindowsOcr.IsImage(extension) ? "ocr" : "local" },
                        { "language", "" }
                    }
                }
            };
            var result = new ConversionResult();
            await EngineHost.RunAsync(request, result, CancellationToken.None).ConfigureAwait(false);
            if (String.IsNullOrEmpty(result.Output))
                throw new InvalidOperationException(String.IsNullOrEmpty(result.Error)
                    ? "Не удалось создать файл Markdown." : result.Error);
            return result.Output;
        }

        private static bool Supports(string extension)
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("explorer-formats.txt")))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                    if (extension.Equals(line.Trim(), StringComparison.OrdinalIgnoreCase))
                        return true;
            }
            return false;
        }

        private sealed class ConversionResult : IProgress<Dictionary<string, object>>
        {
            internal string Output;
            internal string Error;

            public void Report(Dictionary<string, object> message)
            {
                switch (EngineHost.ReadText(message, "event"))
                {
                    case "file":
                        Output = EngineHost.ReadText(message, "output");
                        Error = EngineHost.ReadText(message, message.ContainsKey("empty") ? "empty" : "error");
                        break;
                    case "error":
                        Error = EngineHost.ReadText(message, "text");
                        break;
                }
            }
        }
    }
}
