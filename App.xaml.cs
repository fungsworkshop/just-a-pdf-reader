using System.IO;
using System.Windows;

namespace JustAPDFReader;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var initialFiles = new List<string>(e.Args.Length);
        for (int i = 0; i < e.Args.Length; i++)
        {
            string arg = e.Args[i];
            if (!string.IsNullOrWhiteSpace(arg) && File.Exists(arg))
            {
                initialFiles.Add(Path.GetFullPath(arg));
            }
        }
        var mainWindow = new MainWindow(initialFiles);
        mainWindow.Show();
    }
}
