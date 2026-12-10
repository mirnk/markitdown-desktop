using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace MarkItDownDesktop
{
    internal static class ReleaseUpdateDialog
    {
        internal static bool Show(Window owner)
        {
            var dialog = Program.LoadView<Window>("ReleaseUpdateDialog.xaml");
            dialog.Owner = owner;
            var message = (TextBlock)dialog.FindName("Message");
            var progress = (ProgressBar)dialog.FindName("DownloadProgress");
            var close = (Button)dialog.FindName("Close");
            var install = (Button)dialog.FindName("Install");
            ((TextBlock)dialog.FindName("Current")).Text = "Текущая версия " + Program.Version + Program.EditionLabel;

            var checking = new CancellationTokenSource();
            CancellationTokenSource download = null;
            ReleaseInfo release = null;
            dialog.Loaded += async (sender, args) =>
            {
                var token = checking.Token;
                try
                {
                    release = await ReleaseUpdate.CheckAsync(token);
                    if (token.IsCancellationRequested)
                        return;
                    if (release == null)
                        message.Text = "Установлена актуальная версия.";
                    else
                    {
                        message.Text = "Доступна версия " + release.Version
                            + ". Программа перезапустится после установки.";
                        install.IsEnabled = true;
                    }
                }
                catch (Exception error)
                {
                    if (!token.IsCancellationRequested)
                        message.Text = "Не удалось проверить обновления. " + Failure(error);
                }
                finally { progress.Visibility = Visibility.Collapsed; }
            };
            close.Click += (sender, args) => dialog.Close();
            dialog.Closing += (sender, args) =>
            {
                if (download != null)
                {
                    download.Cancel();
                    args.Cancel = true;
                }
                else
                    checking.Cancel();
            };
            install.Click += async (sender, args) =>
            {
                download = new CancellationTokenSource();
                var token = download.Token;
                install.IsEnabled = false;
                close.Content = "Отменить загрузку";
                message.Text = "Загружаем и проверяем файл обновления…";
                progress.Value = 0;
                progress.IsIndeterminate = false;
                progress.Visibility = Visibility.Visible;
                bool ready = false;
                try
                {
                    await ReleaseUpdate.StartAsync(release, new Progress<double>(value => progress.Value = value), token);
                    ready = true;
                }
                catch (Exception error)
                {
                    message.Text = token.IsCancellationRequested ? "Загрузка отменена." : "Обновление не запущено. " + Failure(error);
                }
                finally
                {
                    download.Dispose();
                    download = null;
                    progress.Visibility = Visibility.Collapsed;
                    close.Content = "Закрыть";
                    install.IsEnabled = true;
                }
                if (ready)
                    dialog.DialogResult = true;
            };
            try { return dialog.ShowDialog() == true; }
            finally { checking.Dispose(); }
        }

        private static string Failure(Exception error)
        {
            return error is OperationCanceledException ? "Истекло время ожидания ответа от GitHub." : error.Message;
        }
    }
}
