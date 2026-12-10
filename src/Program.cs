using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Markup;

[assembly: AssemblyTitle("MarkItDown Desktop")]
[assembly: AssemblyDescription("Convert files to Markdown with Microsoft MarkItDown")]
[assembly: AssemblyProduct("MarkItDown Desktop")]
[assembly: AssemblyVersion(MarkItDownDesktop.Program.Version + ".0")]
[assembly: AssemblyFileVersion(MarkItDownDesktop.Program.Version + ".0")]
[assembly: AssemblyInformationalVersion(MarkItDownDesktop.Program.Version)]

namespace MarkItDownDesktop
{
    internal static class Program
    {
        internal const string Version = "2.1.0";
        internal const string Title = "MarkItDown Desktop";
#if PORTABLE
        internal const string EditionLabel = " · Portable";
        internal static readonly string DataDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MarkItDownData");
#else
        internal const string EditionLabel = "";
        internal static readonly string DataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MarkItDownDesktop");
#endif

        internal static string MutexName(string role)
        {
            string path = Path.GetFullPath(DataDirectory).ToUpperInvariant();
            using (var sha = SHA256.Create())
                return @"Global\MarkItDownDesktop-" + role + "-" +
                    BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(path))).Replace("-", "");
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length != 0 && args[0] == "--ocr-worker")
            {
                int exitCode = WindowsOcr.RunWorker();
                // The worker flushed its response and closed the staged Markdown file.
                // PDF components can stall during CLR finalization, so exit this isolated process directly.
                TerminateProcess(new IntPtr(-1), (uint)exitCode);
                return exitCode;
            }
            if (args.Length != 0 && args[0] == "--convert-here")
                return ExplorerConversion.Run(args);

            bool firstInstance;
            using (var mutex = new Mutex(true, MutexName("Window"), out firstInstance))
            {
                if (!firstInstance)
                {
                    MessageBox.Show("Эта копия MarkItDown Desktop уже запущена.", Title,
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return 0;
                }
                try
                {
                    var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    application.Resources.MergedDictionaries.Add(LoadView<ResourceDictionary>("Theme.xaml"));
                    return application.Run(new MainWindow(args).View);
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        internal static T LoadView<T>(string name)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                return (T)XamlReader.Load(stream);
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    }
}
