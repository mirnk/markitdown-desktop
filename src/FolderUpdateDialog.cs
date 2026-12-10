using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace MarkItDownDesktop
{
    internal sealed class FolderUpdateProfile
    {
        public string Source { get; set; }
        public string Output { get; set; }
    }

    internal static class FolderUpdateDialog
    {
        internal static FolderUpdateProfile Pick(Window owner)
        {
            string path = Path.Combine(Program.DataDirectory, "folder-update-profile.json");
            var json = new JavaScriptSerializer();
            var dialog = Program.LoadView<Window>("FolderUpdateDialog.xaml");
            dialog.Owner = owner;
            var source = (TextBox)dialog.FindName("SourcePath");
            var target = (TextBox)dialog.FindName("TargetPath");
            var error = (TextBlock)dialog.FindName("Error");
            FolderUpdateProfile profile = null;
            try
            {
                if (File.Exists(path))
                {
                    var saved = json.Deserialize<FolderUpdateProfile>(File.ReadAllText(path));
                    if (saved != null)
                    {
                        source.Text = saved.Source ?? "";
                        target.Text = saved.Output ?? "";
                    }
                }
            }
            catch (Exception failure)
            {
                error.Text = "Не удалось открыть сохранённые пути. " + failure.Message;
            }
            ((Button)dialog.FindName("BrowseSource")).Click += (sender, args) =>
                Browse(dialog, source, error, "Выберите папку с исходниками");
            ((Button)dialog.FindName("BrowseTarget")).Click += (sender, args) =>
                Browse(dialog, target, error, "Выберите папку для Markdown");
            ((Button)dialog.FindName("Start")).Click += (sender, args) =>
            {
                try
                {
                    if (!Path.IsPathRooted(source.Text.Trim()) || !Directory.Exists(source.Text.Trim())
                        || !Path.IsPathRooted(target.Text.Trim()) || !Directory.Exists(target.Text.Trim()))
                        throw new IOException("Выберите две существующие папки.");
                    profile = new FolderUpdateProfile
                    {
                        Source = Path.GetFullPath(source.Text.Trim()),
                        Output = Path.GetFullPath(target.Text.Trim())
                    };
                    Directory.CreateDirectory(Program.DataDirectory);
                    File.WriteAllText(path, json.Serialize(profile), new UTF8Encoding(false));
                    dialog.DialogResult = true;
                }
                catch (Exception failure) { error.Text = failure.Message; }
            };
            return dialog.ShowDialog() == true ? profile : null;
        }

        private static void Browse(Window dialog, TextBox folder, TextBlock error, string title)
        {
            try
            {
                string path = FolderPicker.Pick(dialog, title, Directory.Exists(folder.Text) ? folder.Text : "");
                if (path != null)
                {
                    folder.Text = path;
                    error.Text = "";
                }
            }
            catch (Exception failure) { error.Text = failure.Message; }
        }
    }
}
