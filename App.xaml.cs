using System.IO;
using System.Windows;

namespace JustAPDFReader;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? initialFile = e.Args.Length > 0 && File.Exists(e.Args[0]) ? e.Args[0] : null;
        var mainWindow = new MainWindow(initialFile);
        mainWindow.Show();
    }
}
