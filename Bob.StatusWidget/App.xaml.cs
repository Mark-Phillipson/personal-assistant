using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Bob.StatusWidget;

public partial class App : System.Windows.Application
{
    static App()
    {
        if (OperatingSystem.IsWindows())
            SetProcessDpiAwarenessContext(new IntPtr(-4));
    }

    public App()
    {
        DispatcherUnhandledException += (_, e) =>
            Log($"Unhandled WPF dispatcher exception: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log($"Unhandled application exception (terminating={e.IsTerminating}): {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log($"Unobserved task exception: {e.Exception}");
            e.SetObserved();
        };
    }

    private static void Log(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Bob", "Logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "screen-annotation-widget.log"),
                $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never prevent the widget from running.
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
}
