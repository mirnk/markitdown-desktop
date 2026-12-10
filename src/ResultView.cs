using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace MarkItDownDesktop
{
    internal static class ResultView
    {
        private const int PreviewCharacters = 128 * 1024;
        private const int ClipboardBytes = 16 * 1024 * 1024;

        internal static void Show(Window owner, string title, string path, string detail, string output = null)
        {
            var window = Program.LoadView<Window>("ResultWindow.xaml");
            window.Owner = owner;
            var heading = (TextBlock)window.FindName("ResultTitle");
            var location = (TextBlock)window.FindName("ResultPath");
            var text = (TextBox)window.FindName("ResultText");
            var status = (TextBlock)window.FindName("ResultStatus");
            var reveal = (Button)window.FindName("Reveal");
            var copy = (Button)window.FindName("Copy");
            heading.Text = title;
            heading.ToolTip = title;
            location.Text = path;
            location.ToolTip = path;
            location.Visibility = String.IsNullOrEmpty(path) ? Visibility.Collapsed : Visibility.Visible;
            reveal.Visibility = output == null ? Visibility.Collapsed : Visibility.Visible;
            reveal.Click += (sender, args) => Reveal(owner, output);

            if (output == null)
                text.Text = detail;
            else
            {
                text.Text = "Загрузка Markdown…";
                copy.IsEnabled = false;
                window.Loaded += async (sender, args) =>
                {
                    try
                    {
                        var preview = await Task.Run(() =>
                        {
                            using (var reader = File.OpenText(output))
                            {
                                var buffer = new char[PreviewCharacters];
                                int count = reader.ReadBlock(buffer, 0, buffer.Length);
                                return Tuple.Create(new String(buffer, 0, count), reader.Peek() >= 0);
                            }
                        });
                        text.Text = preview.Item1;
                        if (preview.Item2)
                            status.Text = "Показано начало файла";
                        copy.IsEnabled = true;
                    }
                    catch (IOException error) { text.Text = error.Message; }
                    catch (UnauthorizedAccessException error) { text.Text = error.Message; }
                };
            }

            copy.Click += async (sender, args) =>
            {
                copy.IsEnabled = false;
                try
                {
                    string content = output == null ? text.Text : await Task.Run(() =>
                    {
                        if (new FileInfo(output).Length > ClipboardBytes)
                            throw new IOException("Файл больше 16 МБ. Откройте его из Проводника.");
                        return File.ReadAllText(output);
                    });
                    Clipboard.SetText(content);
                    status.Text = "Скопировано в буфер обмена";
                }
                catch (Exception error)
                {
                    status.Text = error.Message;
                }
                finally
                {
                    copy.IsEnabled = true;
                }
            };
            window.ShowDialog();
        }

        internal static void Reveal(Window owner, string output)
        {
            try
            {
                if (!File.Exists(output))
                    throw new IOException("Сохранённый файл не найден.");
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(explorer, "/select,\"" + output + "\"");
            }
            catch (Exception error)
            {
                MessageBox.Show(owner, error.Message, "Проводник", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }
}
