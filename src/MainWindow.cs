using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace MarkItDownDesktop
{
    internal sealed class MainWindow
    {
        private static readonly HashSet<string> SupportedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".docx", ".pptx", ".xlsx", ".xlsm", ".xls", ".csv", ".tsv", ".txt", ".md", ".html",
            ".htm", ".xml", ".json", ".epub", ".msg", ".zip", ".png", ".jpg", ".jpeg", ".bmp", ".tif",
            ".tiff", ".wav", ".mp3", ".m4a", ".mp4"
        };

        private readonly ObservableCollection<ConversionRow> rows = new ObservableCollection<ConversionRow>();
        private readonly ListBox queue;
        private readonly Border queueCard;
        private readonly Border settings;
        private readonly RadioButton advanced;
        private readonly Button convert;
        private readonly TextBlock status;
        private readonly ProgressBar progress;
        private readonly ComboBox method;
        private string outputFolder = "";
        private string inputFolder = "";
        private CancellationTokenSource operation;
        private bool converting;
        private bool adding;
        private bool closeRequested;
        private bool loadedOcrLanguages;

        internal Window View { get; private set; }

        internal MainWindow(string[] args)
        {
            View = Program.LoadView<Window>("MainWindow.xaml");
            queue = Get<ListBox>("Queue");
            queueCard = Get<Border>("QueueCard");
            settings = Get<Border>("Settings");
            advanced = Get<RadioButton>("Advanced");
            convert = Get<Button>("Convert");
            status = Get<TextBlock>("Status");
            progress = Get<ProgressBar>("Progress");
            method = Get<ComboBox>("Method");
            queue.ItemsSource = rows;
            Get<Button>("AppVersion").Content = "v" + Program.Version + Program.EditionLabel;
            Get<TextBlock>("EngineStatus").Text = "Проверяем MarkItDown";

            Get<Button>("AddFiles").Click += async (sender, e) => await PickFiles();
            Get<Button>("AddFolder").Click += async (sender, e) => await PickFolder(true);
            Get<Button>("ChooseFolder").Click += async (sender, e) => await PickFolder(false);
            Get<Button>("UpdateFolder").Click += async (sender, e) => await UpdateFolder();
            Get<Button>("AppVersion").Click += (sender, e) =>
            {
                if (operation == null && !adding && ReleaseUpdateDialog.Show(View))
                    View.Close();
            };
            Get<Button>("ResetFolder").Click += (sender, e) => SetOutputFolder("");
            Get<Button>("ClearQueue").Click += (sender, e) => { rows.Clear(); QueueChanged(); };
            Get<Button>("CheckEngine").Click += async (sender, e) => await RunEngine("prepare");
            Get<Button>("ListPlugins").Click += async (sender, e) => await RunEngine("plugins");
            convert.Click += async (sender, e) => await ConvertOrStop();
            Get<RadioButton>("Simple").Checked += (sender, e) => UpdateMode();
            advanced.Checked += (sender, e) => UpdateMode();
            method.SelectionChanged += (sender, e) => UpdateMethod();
            Get<CheckBox>("Audio").Checked += (sender, e) => UpdateMethod();
            Get<CheckBox>("Audio").Unchecked += (sender, e) => UpdateMethod();
            queueCard.PreviewDragOver += OnDragOver;
            queueCard.DragLeave += (sender, e) => queueCard.BorderBrush = Brush("Line");
            queueCard.PreviewDrop += async (sender, e) =>
            {
                queueCard.BorderBrush = Brush("Line");
                e.Handled = true;
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null)
                    await AddPaths(files);
            };
            queue.MouseDoubleClick += (sender, e) =>
            {
                var item = FindQueueItem(e.OriginalSource);
                if (item != null)
                    ShowResult((ConversionRow)item.Content);
            };
            queue.PreviewMouseRightButtonDown += (sender, e) =>
            {
                var item = FindQueueItem(e.OriginalSource);
                if (item != null && !item.IsSelected)
                    queue.SelectedItem = item.Content;
            };
            SetContextMenu();
            View.PreviewKeyDown += OnKeyDown;
            View.Closing += (sender, e) =>
            {
                if (operation != null)
                {
                    e.Cancel = true;
                    closeRequested = true;
                    Stop();
                }
            };
            View.Loaded += async (sender, e) =>
            {
                if (args.Length != 0)
                    await AddPaths(args);
                await RunEngine("check");
            };
            View.Loaded += async (sender, e) =>
            {
                var update = await ReleaseUpdate.CheckDailyAsync();
                if (update != null && View.IsLoaded)
                    Get<Button>("AppVersion").Content = "Обновление " + update.Version;
            };

            UpdateMode();
            UpdateMethod();
            QueueChanged();
        }

        private T Get<T>(string name) where T : class
        {
            return (T)View.FindName(name);
        }

        private Brush Brush(string name)
        {
            return (Brush)View.FindResource(name);
        }

        private bool IsAdvanced { get { return advanced.IsChecked == true; } }
        private bool CanEdit { get { return !converting && !adding; } }
        private string Method { get { return (string)((ComboBoxItem)method.SelectedItem).Tag; } }

        private void UpdateMode()
        {
            settings.Visibility = IsAdvanced ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("AddFolder").Visibility = settings.Visibility;
            Get<Button>("ClearQueue").Visibility = settings.Visibility;
            SetOutputFolder(outputFolder);
        }

        private void UpdateMethod()
        {
            bool local = Method == "local";
            bool ocr = Method == "ocr";
            Get<StackPanel>("LocalFields").Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            Get<StackPanel>("OcrFields").Visibility = ocr ? Visibility.Visible : Visibility.Collapsed;
            Get<StackPanel>("CloudFields").Visibility = local || ocr ? Visibility.Collapsed : Visibility.Visible;
            Get<StackPanel>("AnalyzerFields").Visibility = Method == "content" ? Visibility.Visible : Visibility.Collapsed;
            Get<StackPanel>("AudioFields").Visibility = Get<CheckBox>("Audio").IsChecked == true
                ? Visibility.Visible : Visibility.Collapsed;
            Get<Expander>("FormatFields").Visibility = ocr ? Visibility.Collapsed : Visibility.Visible;
            Get<TextBlock>("MethodHint").Text = local
                ? "Извлекает текст, заголовки и таблицы. Для сканов выберите OCR."
                : ocr ? "Распознаёт текст в PDF, PNG, JPEG, BMP и TIFF на компьютере."
                : "Отправляет документы на ваш ресурс Azure. Возможна платная обработка.";
            if (ocr && !loadedOcrLanguages)
            {
                loadedOcrLanguages = true;
                var languages = Get<ComboBox>("OcrLanguage");
                languages.Items.Add(new ComboBoxItem { Content = "По языку Windows", Tag = "" });
                languages.SelectedIndex = 0;
                try
                {
                    foreach (var language in WindowsOcr.Languages())
                        languages.Items.Add(new ComboBoxItem { Content = language.Value, Tag = language.Key });
                    if (languages.Items.Count == 1)
                        Get<TextBlock>("MethodHint").Text = "Установите нужный язык распознавания в параметрах Windows.";
                }
                catch (Exception error)
                {
                    SetStatus("Не удалось получить языки OCR Windows. " + error.Message);
                }
            }
        }

        private void SetOutputFolder(string path)
        {
            outputFolder = path;
            string label = path.Length == 0 ? "Рядом с исходниками" : path;
            var folder = Get<TextBlock>("FolderLabel");
            folder.Text = label;
            folder.ToolTip = label;
            var summary = Get<TextBlock>("OutputSummary");
            summary.Text = IsAdvanced ? label : "Рядом с исходниками";
            summary.ToolTip = summary.Text;
            UpdateControls();
        }

        private void UpdateControls()
        {
            Get<Button>("AddFiles").IsEnabled = CanEdit;
            Get<Button>("AddFolder").IsEnabled = CanEdit;
            Get<Button>("ResetFolder").IsEnabled = outputFolder.Length != 0;
            Get<Button>("ClearQueue").IsEnabled = CanEdit && rows.Count != 0;
            Get<Button>("UpdateFolder").IsEnabled = operation == null && !adding;
            Get<Button>("AppVersion").IsEnabled = operation == null && !adding;
            Get<Button>("CheckEngine").IsEnabled = operation == null && !adding;
            Get<Button>("ListPlugins").IsEnabled = operation == null && !adding;
            Get<StackPanel>("Modes").IsEnabled = !converting;
            settings.IsEnabled = !converting;
            convert.IsEnabled = converting ? !operation.IsCancellationRequested
                : operation == null && !adding && rows.Any(row => row.CanConvert);
            string label = converting
                ? (operation.IsCancellationRequested ? "Останавливаем…" : "Остановить") : "Преобразовать в .md";
            Get<TextBlock>("ConvertText").Text = label;
            AutomationProperties.SetName(convert, label);
            Get<System.Windows.Shapes.Path>("ConvertIcon").Data = (Geometry)View.FindResource(converting ? "StopIcon" : "ArrowIcon");
        }

        private void SetStatus(string text)
        {
            status.Text = text;
            status.ToolTip = text;
        }

        private async Task PickFiles()
        {
            if (!CanEdit)
                return;
            var dialog = new OpenFileDialog
            {
                Title = "Выберите исходные файлы",
                Multiselect = true,
                CheckFileExists = true,
                InitialDirectory = inputFolder,
                Filter = "Все файлы (*.*)|*.*|Документы и таблицы|*.pdf;*.docx;*.pptx;*.xlsx;*.xlsm;*.xls;*.csv;*.txt;*.md;*.html;*.epub;*.msg;*.zip|Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff"
            };
            if (dialog.ShowDialog(View) == true)
            {
                inputFolder = Path.GetDirectoryName(dialog.FileName);
                await AddPaths(dialog.FileNames);
            }
        }

        private async Task PickFolder(bool import)
        {
            if (!CanEdit)
                return;
            try
            {
                string path = FolderPicker.Pick(View,
                    import ? "Выберите папку с исходными файлами" : "Выберите папку для Markdown",
                    import ? inputFolder : outputFolder);
                if (path == null)
                    return;
                if (import)
                {
                    inputFolder = path;
                    await AddPaths(new[] { path });
                }
                else
                    SetOutputFolder(path);
            }
            catch (Exception error)
            {
                SetStatus(error.Message);
            }
        }

        private void OnDragOver(object sender, DragEventArgs e)
        {
            bool allowed = CanEdit && e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
            queueCard.BorderBrush = Brush(allowed ? "Accent" : "Line");
            e.Handled = true;
        }

        private async Task UpdateFolder()
        {
            if (operation != null || adding)
                return;
            var profile = FolderUpdateDialog.Pick(View);
            if (profile == null)
                return;
            string[] paths = null;
            operation = new CancellationTokenSource();
            CancellationToken stop = operation.Token;
            converting = true;
            SetStatus("Ищем файлы в папке и подпапках…");
            UpdateControls();
            try
            {
                char[] separators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
                string exclude = profile.Source.TrimEnd(separators).Equals(profile.Output.TrimEnd(separators),
                    StringComparison.OrdinalIgnoreCase) ? null : profile.Output;
                paths = await Task.Run(() => ExplorerConversion.CollectFiles(new[] { profile.Source }, exclude, stop));
                stop.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) { SetStatus("Обновление остановлено"); }
            catch (Exception error) { SetStatus(error.Message); }
            finally
            {
                operation.Dispose();
                operation = null;
                converting = false;
                UpdateControls();
            }
            if (closeRequested)
            {
                View.Close();
                return;
            }
            if (paths == null)
                return;
            if (paths.Length == 0)
            {
                SetStatus("В исходной папке и её подпапках нет поддерживаемых файлов.");
                return;
            }
            var known = rows.ToDictionary(row => row.Source, StringComparer.OrdinalIgnoreCase);
            var batch = new List<ConversionRow>();
            foreach (string path in paths)
            {
                ConversionRow row;
                if (!known.TryGetValue(path, out row))
                {
                    row = new ConversionRow(path);
                    rows.Add(row);
                }
                batch.Add(row);
            }
            QueueChanged();
            await RunEngine("convert", batch.ToArray(),
                new Dictionary<string, object> { { "language", "" } }, profile);
        }

        private async Task AddPaths(IEnumerable<string> inputs)
        {
            if (!CanEdit)
                return;
            adding = true;
            UpdateControls();
            try
            {
                var paths = await Task.Run(() => ExpandInputs(inputs));
                var known = new HashSet<string>(rows.Select(row => row.Source), StringComparer.OrdinalIgnoreCase);
                int added = 0;
                foreach (string path in paths)
                {
                    if (known.Add(path))
                    {
                        rows.Add(new ConversionRow(path));
                        added++;
                    }
                }
                QueueChanged();
                if (paths.Count == 0)
                    SetStatus("В выбранной папке нет подходящих файлов или путь недоступен.");
                else if (added == 0)
                    SetStatus("Выбранные файлы уже в списке.");
            }
            catch (Exception error)
            {
                SetStatus(error.Message);
            }
            finally
            {
                adding = false;
                UpdateControls();
            }
        }

        private static List<string> ExpandInputs(IEnumerable<string> inputs)
        {
            var result = new List<string>();
            foreach (string input in inputs)
            {
                if (File.Exists(input))
                    result.Add(Path.GetFullPath(input));
                else if (Directory.Exists(input))
                {
                    result.AddRange(Directory.EnumerateFiles(Path.GetFullPath(input))
                        .Where(path => SupportedFiles.Contains(Path.GetExtension(path)))
                        .OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase));
                }
            }
            return result;
        }

        private void QueueChanged()
        {
            Get<Grid>("EmptyQueue").Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<Grid>("QueueContent").Visibility = rows.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("QueueCount").Text = rows.Count.ToString();
            if (operation == null)
                SetStatus(rows.Count == 0 ? "Результат сохраняется в UTF-8"
                    : rows.Any(row => row.CanConvert) ? "Ctrl+Enter запускает преобразование"
                    : "Двойной щелчок открывает результат");
            UpdateControls();
        }

        private ListBoxItem FindQueueItem(object source)
        {
            var element = source as DependencyObject;
            return element == null ? null : ItemsControl.ContainerFromElement(queue, element) as ListBoxItem;
        }

        private async void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control && CanEdit)
            {
                e.Handled = true;
                await PickFiles();
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && convert.IsEnabled)
            {
                e.Handled = true;
                await ConvertOrStop();
            }
            else if (e.Key == Key.Escape && converting)
            {
                e.Handled = true;
                Stop();
            }
            else if (queue.IsKeyboardFocusWithin && e.Key == Key.Delete && CanEdit)
            {
                e.Handled = true;
                ChangeSelection(false);
            }
            else if (queue.IsKeyboardFocusWithin && e.Key == Key.Enter && !converting)
            {
                e.Handled = true;
                ShowResult(queue.SelectedItem as ConversionRow);
            }
        }

        private void SetContextMenu()
        {
            var menu = new ContextMenu();
            var open = new MenuItem { Header = "Открыть результат" };
            var reveal = new MenuItem { Header = "Показать в Проводнике" };
            var again = new MenuItem { Header = "Добавить в очередь снова" };
            var remove = new MenuItem { Header = "Убрать из списка", InputGestureText = "Del" };
            open.Click += (sender, e) => ShowResult(queue.SelectedItem as ConversionRow);
            reveal.Click += (sender, e) =>
            {
                var row = queue.SelectedItem as ConversionRow;
                if (row != null && row.Output != null)
                    ResultView.Reveal(View, row.Output);
            };
            again.Click += (sender, e) => ChangeSelection(true);
            remove.Click += (sender, e) => ChangeSelection(false);
            menu.Items.Add(open);
            menu.Items.Add(reveal);
            menu.Items.Add(new Separator());
            menu.Items.Add(again);
            menu.Items.Add(remove);
            menu.Opened += (sender, e) =>
            {
                var row = queue.SelectedItem as ConversionRow;
                open.IsEnabled = !converting && row != null && row.HasResult;
                reveal.IsEnabled = !converting && row != null && row.Output != null;
                again.IsEnabled = CanEdit && queue.SelectedItems.Cast<ConversionRow>().Any(item => item.State != "Pending");
                remove.IsEnabled = CanEdit && row != null;
            };
            queue.ContextMenu = menu;
        }

        private void ChangeSelection(bool retry)
        {
            if (!CanEdit)
                return;
            foreach (var row in queue.SelectedItems.Cast<ConversionRow>().ToArray())
            {
                if (retry)
                    row.Update("Pending");
                else
                    rows.Remove(row);
            }
            QueueChanged();
        }

        private void ShowResult(ConversionRow row)
        {
            if (converting || row == null || !row.HasResult)
                return;
            if (row.Output != null)
                ResultView.Show(View, Path.GetFileName(row.Output), row.Output, null, row.Output);
            else
                ResultView.Show(View, row.StatusLabel, row.Source, row.Detail);
        }

        private async Task ConvertOrStop()
        {
            if (converting)
            {
                Stop();
                return;
            }
            if (operation != null || adding)
                return;
            var batch = rows.Where(row => row.CanConvert).ToArray();
            if (batch.Length == 0)
                return;
            var options = ReadOptions();
            if (options != null)
                await RunEngine("convert", batch, options);
        }

        private Dictionary<string, object> ReadOptions()
        {
            bool extra = IsAdvanced;
            string mode = extra ? Method : "local";
            bool cloud = mode == "docintel" || mode == "content";
            bool hints = extra && mode != "ocr";
            string endpoint = cloud ? Get<TextBox>("Endpoint").Text.Trim() : "";
            string extension = hints ? Get<TextBox>("Extension").Text.Trim() : "";
            string mime = hints ? Get<TextBox>("Mime").Text.Trim().ToLowerInvariant() : "";
            bool audio = extra && mode == "local" && Get<CheckBox>("Audio").IsChecked == true;
            string language = audio ? Get<TextBox>("AudioLanguage").Text.Trim() : "ru-RU";
            Uri uri;
            if (cloud && (!Uri.TryCreate(endpoint, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps
                || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0))
                return Invalid("Endpoint", "Укажите адрес ресурса Azure, начинающийся с https://.");
            if (extension.Length != 0 && !Regex.IsMatch(extension, @"^\.?[a-zA-Z0-9][a-zA-Z0-9_-]*$"))
                return Invalid("Extension", "Укажите расширение файла. Например, .txt.");
            if (mime.Length != 0 && !Regex.IsMatch(mime, @"^[^\s/;]+/[^\s/;]+$"))
                return Invalid("Mime", "Укажите MIME-тип в формате тип/подтип.");
            if (audio && language.Length != 0 && !Regex.IsMatch(language, @"^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})*$"))
                return Invalid("AudioLanguage", "Укажите язык аудио. Например, ru-RU.");
            if (mode == "ocr")
                language = (string)((ComboBoxItem)Get<ComboBox>("OcrLanguage").SelectedItem).Tag;
            else if (language.Length == 0)
                language = "ru-RU";
            return new Dictionary<string, object>
            {
                { "mode", mode }, { "endpoint", endpoint },
                { "key", cloud ? Get<PasswordBox>("AzureKey").Password.Trim() : "" },
                { "analyzer", mode == "content" ? Get<TextBox>("Analyzer").Text.Trim() : "" },
                { "extension", extension.Length == 0 ? "" : "." + extension.TrimStart('.').ToLowerInvariant() },
                { "mime", mime }, { "charset", hints ? Get<TextBox>("Charset").Text.Trim() : "" },
                { "language", language }, { "audio", audio },
                { "keep_data", extra && mode == "local" && Get<CheckBox>("KeepImages").IsChecked == true },
                { "plugins", extra && mode == "local" && Get<CheckBox>("Plugins").IsChecked == true },
                { "skip", extra && Get<ComboBox>("Collision").SelectedIndex == 1 }
            };
        }

        private Dictionary<string, object> Invalid(string field, string message)
        {
            if (field == "Extension" || field == "Mime")
                Get<Expander>("FormatFields").IsExpanded = true;
            Get<Control>(field).Focus();
            SetStatus(message);
            return null;
        }

        private void Stop()
        {
            if (operation == null || operation.IsCancellationRequested)
                return;
            operation.Cancel();
            SetStatus("Останавливаем текущую операцию…");
            UpdateControls();
        }

        private async Task RunEngine(string action, ConversionRow[] batch = null, Dictionary<string, object> options = null,
            FolderUpdateProfile folder = null)
        {
            if (operation != null)
                return;
            converting = batch != null;
            var request = new Dictionary<string, object> { { "action", action } };
            if (converting)
            {
                request.Add("files", batch.Select(row => row.Source).ToArray());
                request.Add("output", folder == null ? (IsAdvanced ? outputFolder : "") : folder.Output);
                request.Add("options", options);
                if (folder != null)
                {
                    request.Add("update_source", folder.Source);
                    request.Add("auto_ocr", true);
                }
                foreach (var row in batch)
                    row.Update("Pending");
            }

            operation = new CancellationTokenSource();
            CancellationToken stop = operation.Token;
            UpdateControls();
            progress.Maximum = batch == null ? 1 : batch.Length;
            progress.Value = 0;
            progress.Visibility = Visibility.Visible;
            progress.IsIndeterminate = true;
            if (action != "check")
                SetStatus("Подготовка…");

            string error = null;
            string plugins = "";
            bool stopped = false;
            bool engineMissing = false;
            var updates = new Progress<Dictionary<string, object>>(message =>
            {
                string text = EngineHost.ReadText(message, "text");
                switch (EngineHost.ReadText(message, "event"))
                {
                    case "status":
                        if (action != "check" && !stop.IsCancellationRequested)
                            SetStatus(text);
                        progress.IsIndeterminate = true;
                        break;
                    case "engine":
                        SetEngine("MarkItDown " + EngineHost.ReadText(message, "version"), "Good",
                            (bool)message["private"] ? "Копия приложения" : "Установленный Python");
                        break;
                    case "engine_missing":
                        engineMissing = true;
                        SetEngine("MarkItDown установится при конвертации", "Warn", null);
                        break;
                    case "start":
                        batch[(int)message["index"]].Update("Working");
                        if (!stop.IsCancellationRequested)
                            SetStatus(text);
                        progress.IsIndeterminate = false;
                        break;
                    case "file":
                        UpdateRow(batch[(int)message["index"]], message);
                        progress.IsIndeterminate = false;
                        progress.Value++;
                        break;
                    case "stopped": stopped = true; break;
                    case "plugins": plugins = text; break;
                    case "error": error = text; break;
                }
            });

            try
            {
                await EngineHost.RunAsync(request, updates, stop);
            }
            catch (OperationCanceledException) { stopped = true; }
            catch (Exception failure) { error = failure.Message; }
            finally
            {
                operation.Dispose();
                operation = null;
                progress.Visibility = Visibility.Hidden;
                progress.IsIndeterminate = false;
                converting = false;
                UpdateControls();
            }

            if (closeRequested)
            {
                View.Close();
                return;
            }
            if (error != null)
            {
                if (batch != null)
                    foreach (var row in batch.Where(row => row.State == "Pending" || row.State == "Working"))
                        row.Update("Failed", detail: error);
                SetStatus("Операция завершилась с ошибкой");
                if (action == "check")
                    SetEngine("Проверка MarkItDown не удалась", "Bad", error);
                else
                    ResultView.Show(View, "Ошибка обработки", "", error);
                UpdateControls();
                return;
            }
            if (batch != null)
            {
                if (stopped)
                    foreach (var row in batch.Where(row => row.State == "Working"))
                        row.Update("Canceled");
                ShowBatchSummary(batch, stopped);
            }
            else if (action != "check")
            {
                SetStatus(engineMissing ? "Движок будет установлен при первом преобразовании" : "Движок проверен");
                if (action == "plugins")
                    ResultView.Show(View, "Плагины MarkItDown", "",
                        plugins.Length == 0 ? "Установленные плагины не найдены." : plugins);
            }
        }

        private void SetEngine(string label, string color, string detail)
        {
            var engine = Get<TextBlock>("EngineStatus");
            engine.Text = label;
            engine.ToolTip = detail;
            Get<System.Windows.Shapes.Ellipse>("EngineDot").Fill = Brush(color);
        }

        private static void UpdateRow(ConversionRow row, Dictionary<string, object> message)
        {
            if (message.ContainsKey("output"))
                row.Update("Saved", output: EngineHost.ReadText(message, "output"));
            else if (message.ContainsKey("empty"))
                row.Update("Empty", detail: EngineHost.ReadText(message, "empty"));
            else if (message.ContainsKey("skipped"))
                row.Update("Skipped", detail: "Файл с таким именем уже есть.\r\n" + EngineHost.ReadText(message, "skipped"));
            else if (message.ContainsKey("unchanged"))
                row.Update("Unchanged", output: EngineHost.ReadText(message, "unchanged"));
            else if (message.ContainsKey("conflict"))
                row.Update("Conflict", detail: "В Markdown есть ручные правки. Существующий файл сохранён.\r\n"
                    + EngineHost.ReadText(message, "conflict"));
            else
                row.Update("Failed", detail: EngineHost.ReadText(message, "error"));
        }

        private void ShowBatchSummary(IEnumerable<ConversionRow> batch, bool stopped)
        {
            var counts = batch.GroupBy(row => row.State).ToDictionary(group => group.Key, group => group.Count());
            var outcome = new List<string>();
            int count;
            if (counts.TryGetValue("Saved", out count))
                outcome.Add("Сохранено " + count);
            if (counts.TryGetValue("Empty", out count))
                outcome.Add("Без текста " + count);
            if (counts.TryGetValue("Skipped", out count))
                outcome.Add("Пропущено " + count);
            if (counts.TryGetValue("Unchanged", out count))
                outcome.Add("Без изменений " + count);
            if (counts.TryGetValue("Conflict", out count))
                outcome.Add("Конфликтов " + count);
            if (counts.TryGetValue("Failed", out count))
                outcome.Add("Ошибок " + count);
            if (stopped)
                outcome.Insert(0, "Остановлено");
            if (batch.Any(row => row.HasResult))
                outcome.Add("Двойной щелчок открывает результат");
            SetStatus(String.Join("  ·  ", outcome));
        }
    }
}
