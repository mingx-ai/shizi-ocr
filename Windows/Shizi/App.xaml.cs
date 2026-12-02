using System.Windows;
#if SHIZI_SMOKE
using System;
using System.IO;
using Windows.Storage;
#endif

namespace Shizi;

public partial class App : Application
{
#if SHIZI_SMOKE
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        string report = Path.Combine(ApplicationData.Current.LocalFolder.Path, "smoke.txt");
        try
        {
            await ReleaseSmoke.RunAsync(report);
            Shutdown(0);
        }
        catch (Exception ex)
        {
            if (!File.Exists(report)) File.WriteAllText(report, "FAIL " + ex);
            Shutdown(1);
        }
    }
#else
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        MainWindow = new MainWindow();
        MainWindow.Show();
    }
#endif
}
