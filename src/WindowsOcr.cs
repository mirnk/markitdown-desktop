using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MarkItDownDesktop
{
    internal static class WindowsOcr
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static readonly HashSet<string> ImageTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff" };

        internal static bool IsImage(string extension)
        {
            return ImageTypes.Contains(extension);
        }

        internal static IEnumerable<KeyValuePair<string, string>> Languages()
        {
            return OcrEngine.AvailableRecognizerLanguages
                .Select(language => new KeyValuePair<string, string>(language.LanguageTag, language.NativeName))
                .OrderBy(item => item.Value)
                .ToArray();
        }

        internal static int RunWorker()
        {
            var json = new JavaScriptSerializer();
            object result;
            try
            {
                Dictionary<string, string> request;
                using (var input = new StreamReader(Console.OpenStandardInput(), Utf8))
                    request = json.Deserialize<Dictionary<string, string>>(input.ReadToEnd());
                string text = Recognize(request["file"], request["language"]);
                if (String.IsNullOrWhiteSpace(text))
                    result = new { empty = "OCR Windows не нашёл текст. Проверьте язык и качество скана." };
                else
                {
                    File.WriteAllText(request["markdown_path"], text, Utf8);
                    result = new { written = true };
                }
            }
            catch (Exception error)
            {
                result = new { error = error.Message };
            }
            using (var output = new StreamWriter(Console.OpenStandardOutput(), Utf8))
                output.WriteLine(json.Serialize(result));
            return 0;
        }

        private static string Recognize(string path, string language)
        {
            string extension = Path.GetExtension(path);
            bool pdf = String.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase);
            if (!pdf && !IsImage(extension))
                throw new InvalidOperationException("OCR Windows поддерживает PDF, PNG, JPEG, BMP и TIFF. Для других файлов выберите MarkItDown.");

            string preferred = String.IsNullOrEmpty(language) ? CultureInfo.CurrentCulture.Name : language;
            var engine = String.IsNullOrEmpty(preferred) ? null : OcrEngine.TryCreateFromLanguage(new Language(preferred));
            if (engine == null && String.IsNullOrEmpty(language))
                engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null && String.IsNullOrEmpty(language))
            {
                var first = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault();
                if (first != null)
                    engine = OcrEngine.TryCreateFromLanguage(first);
            }
            if (engine == null)
                throw new InvalidOperationException("Для этого языка не установлен компонент OCR. Откройте «Параметры Windows → Время и язык → Язык и регион».");

            var file = Wait(StorageFile.GetFileFromPathAsync(path));
            var markdown = new StringBuilder();
            if (pdf)
            {
                var document = Wait(PdfDocument.LoadFromFileAsync(file));
                for (uint index = 0; index < document.PageCount; index++)
                {
                    using (var page = document.GetPage(index))
                    using (var stream = new InMemoryRandomAccessStream())
                    {
                        double scale = Scale(page.Size.Width, page.Size.Height, 2.5);
                        var render = new PdfPageRenderOptions
                        {
                            DestinationWidth = (uint)Math.Max(1, Math.Round(page.Size.Width * scale)),
                            DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * scale))
                        };
                        Wait(page.RenderToStreamAsync(stream, render));
                        stream.Seek(0);
                        var decoder = Wait(BitmapDecoder.CreateAsync(stream));
                        AppendPage(markdown, ReadFrame(Wait(decoder.GetFrameAsync(0)), engine), index, document.PageCount);
                    }
                }
            }
            else
            {
                using (var stream = Wait(file.OpenAsync(FileAccessMode.Read)))
                {
                    var decoder = Wait(BitmapDecoder.CreateAsync(stream));
                    for (uint index = 0; index < decoder.FrameCount; index++)
                        AppendPage(markdown, ReadFrame(Wait(decoder.GetFrameAsync(index)), engine), index, decoder.FrameCount);
                }
            }
            return markdown.ToString();
        }

        private static string ReadFrame(BitmapFrame frame, OcrEngine engine)
        {
            double scale = Scale(frame.OrientedPixelWidth, frame.OrientedPixelHeight, 1);
            var transform = new BitmapTransform();
            if (scale < 1)
            {
                transform.ScaledWidth = (uint)Math.Max(1, Math.Floor(frame.PixelWidth * scale));
                transform.ScaledHeight = (uint)Math.Max(1, Math.Floor(frame.PixelHeight * scale));
            }
            using (var bitmap = Wait(frame.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage)))
            {
                var result = Wait(engine.RecognizeAsync(bitmap));
                return String.Join("\n", result.Lines.Select(line => line.Text));
            }
        }

        private static double Scale(double width, double height, double desired)
        {
            uint limit = Math.Min(4096U, OcrEngine.MaxImageDimension);
            return Math.Min(desired, limit / Math.Max(1, Math.Max(width, height)));
        }

        private static void AppendPage(StringBuilder markdown, string text, uint index, uint total)
        {
            if (String.IsNullOrWhiteSpace(text))
                return;
            if (markdown.Length != 0)
                markdown.Append("\n");
            if (total > 1)
                markdown.Append("<!-- Страница ").Append(index + 1).Append(" -->\n\n");
            markdown.Append(text).Append('\n');
        }

        private static T Wait<T>(IAsyncOperation<T> operation)
        {
            try
            {
                while (operation.Status == AsyncStatus.Started)
                    Thread.Sleep(12);
                return operation.GetResults();
            }
            finally { operation.Close(); }
        }

        private static void Wait(IAsyncAction action)
        {
            try
            {
                while (action.Status == AsyncStatus.Started)
                    Thread.Sleep(12);
                action.GetResults();
            }
            finally { action.Close(); }
        }
    }
}
