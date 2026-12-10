using System;
using System.ComponentModel;
using System.IO;

namespace MarkItDownDesktop
{
    internal sealed class ConversionRow : INotifyPropertyChanged
    {
        internal ConversionRow(string source)
        {
            Source = source;
            Name = Path.GetFileName(source);
            DirectoryName = Path.GetDirectoryName(source);
            string extension = Path.GetExtension(source).TrimStart('.').ToUpperInvariant();
            TypeLabel = extension.Length == 0 ? "ФАЙЛ" : extension.Substring(0, Math.Min(4, extension.Length));
            Update("Pending");
        }

        public string Name { get; private set; }
        public string Source { get; private set; }
        public string TypeLabel { get; private set; }
        public string State { get; private set; }
        public string StatusLabel { get; private set; }
        public string Subtitle { get { return Output == null ? DirectoryName : Path.GetFileName(Output); } }
        internal string Output { get; private set; }
        internal string Detail { get; private set; }
        private string DirectoryName { get; set; }
        internal bool CanConvert { get { return State != "Saved" && State != "Skipped" && State != "Unchanged"; } }
        internal bool HasResult { get { return Output != null || Detail != null; } }

        public event PropertyChangedEventHandler PropertyChanged;

        internal void Update(string state, string output = null, string detail = null)
        {
            State = state;
            Output = output;
            Detail = detail;
            switch (state)
            {
                case "Working": StatusLabel = "Обработка"; break;
                case "Saved": StatusLabel = "Готово"; break;
                case "Empty": StatusLabel = "Нет текста"; break;
                case "Failed": StatusLabel = "Ошибка"; break;
                case "Skipped": StatusLabel = "Пропущен"; break;
                case "Unchanged": StatusLabel = "Без изменений"; break;
                case "Conflict": StatusLabel = "Конфликт"; break;
                case "Canceled": StatusLabel = "Остановлен"; break;
                default: StatusLabel = "В очереди"; break;
            }
            var handler = PropertyChanged;
            if (handler != null)
                handler(this, new PropertyChangedEventArgs(null));
        }
    }
}
