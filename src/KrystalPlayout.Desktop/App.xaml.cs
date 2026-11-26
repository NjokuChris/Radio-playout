using System.IO;
using System.Windows;

namespace KrystalPlayout.Desktop;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "krystal_desktop_crash.log"), e.Exception.ToString()); } catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "krystal_desktop_crash.log"), e.ExceptionObject?.ToString() ?? "Unknown"); } catch { }
        };
    }
}

