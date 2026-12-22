using System.IO;
using System.Windows;

namespace JustAPDFReader;

public partial class App : Application
{
    private nint _singleInstanceMutex;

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

        if (!NativeWinApi.TryAcquireSingleInstance(out _singleInstanceMutex))
        {
            NativeWinApi.TryForwardFilesToExistingInstance(initialFiles);
            Shutdown();
            return;
        }

        var mainWindow = new MainWindow(initialFiles);
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        NativeWinApi.ReleaseSingleInstanceMutex(ref _singleInstanceMutex);
        base.OnExit(e);
    }
}
