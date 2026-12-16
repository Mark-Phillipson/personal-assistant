using System.Runtime.InteropServices;

namespace Bob.StatusWidget;

public partial class App : System.Windows.Application
{
    static App()
    {
        if (OperatingSystem.IsWindows())
            SetProcessDpiAwarenessContext(new IntPtr(-4));
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
}
