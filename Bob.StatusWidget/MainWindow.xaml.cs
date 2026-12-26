using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows.Input;

namespace Bob.StatusWidget;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attribute,
        ref int value,
        int valueSize);

    private readonly DispatcherTimer _elapsedTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _saveBoundsTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Bob",
        "StatusWidget.json");
    private DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private DateTimeOffset? _completedAt;
    private readonly ScreenAnnotationOverlayWindow _annotationOverlay = new();
    private readonly ScreenAnnotationPipeServer _annotationPipeServer = new();
    private readonly CancellationTokenSource _annotationCancellation = new();

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => EnableDarkTitleBar();
        RestoreWindowBounds();

        _elapsedTimer.Tick += (_, _) => UpdateElapsed();
        _elapsedTimer.Start();

        _saveBoundsTimer.Tick += (_, _) =>
        {
            _saveBoundsTimer.Stop();
            SaveWindowBounds();
        };

        LocationChanged += WindowBoundsChanged;
        SizeChanged += WindowBoundsChanged;
        Closing += (_, _) =>
        {
            _saveBoundsTimer.Stop();
            SaveWindowBounds();
        };

        Loaded += async (_, _) =>
        {
            _ = _annotationPipeServer.RunAsync(_annotationOverlay, _annotationCancellation.Token);
            await ListenForBobAsync();
        };
        Closed += (_, _) => _annotationCancellation.Cancel();
    }

    private void EnableDarkTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var enabled = 1;

        var result = DwmSetWindowAttribute(
            hwnd,
            DwmwaUseImmersiveDarkMode,
            ref enabled,
            sizeof(int));

        // Attribute 19 is supported by some earlier Windows 10 builds.
        if (result != 0)
        {
            DwmSetWindowAttribute(
                hwnd,
                DwmwaUseImmersiveDarkModeLegacy,
                ref enabled,
                sizeof(int));
        }
    }

    private void RestoreWindowBounds()
    {
        try
        {
            if (!File.Exists(_settingsPath))
                return;

            var saved = JsonSerializer.Deserialize<WindowBounds>(File.ReadAllText(_settingsPath));
            if (saved is null)
                return;

            var virtualLeft = SystemParameters.VirtualScreenLeft;
            var virtualTop = SystemParameters.VirtualScreenTop;
            var virtualWidth = SystemParameters.VirtualScreenWidth;
            var virtualHeight = SystemParameters.VirtualScreenHeight;

            Width = Math.Clamp(saved.Width, MinWidth, Math.Max(MinWidth, virtualWidth));
            Height = Math.Clamp(saved.Height, MinHeight, Math.Max(MinHeight, virtualHeight));
            Left = Math.Clamp(saved.Left, virtualLeft, virtualLeft + virtualWidth - Width);
            Top = Math.Clamp(saved.Top, virtualTop, virtualTop + virtualHeight - Height);
        }
        catch
        {
            // Ignore missing, malformed, or inaccessible settings and use the default position.
        }
    }

    private void WindowBoundsChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Normal)
            return;

        _saveBoundsTimer.Stop();
        _saveBoundsTimer.Start();
    }

    private void SaveWindowBounds()
    {
        if (WindowState != WindowState.Normal)
            return;

        try
        {
            var directory = Path.GetDirectoryName(_settingsPath)!;
            Directory.CreateDirectory(directory);

            var bounds = new WindowBounds(Left, Top, Width, Height);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(bounds));
        }
        catch
        {
            // Persisting window placement must not interrupt the widget.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Alt) == 0)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.M)
        {
            e.Handled = true;
            MinimiseButton_Click(this, new RoutedEventArgs());
        }
        else if (key == Key.C)
        {
            e.Handled = true;
            CloseButton_Click(this, new RoutedEventArgs());
        }
    }

    private void MinimiseButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private async Task ListenForBobAsync()
    {
        while (true)
        {
            try
            {
                await using var pipe = new NamedPipeClientStream(
                    ".", "BobActivityStatus", PipeDirection.In, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(3000);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                while (pipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync();
                    if (line is null)
                        break;

                    var snapshot = JsonSerializer.Deserialize<ActivitySnapshot>(line,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (snapshot is not null)
                        Dispatcher.Invoke(() => ApplySnapshot(snapshot));
                }
            }
            catch (TimeoutException)
            {
                // Bob may not have started yet.
            }
            catch (IOException)
            {
                // Reconnect after Bob restarts or the pipe closes.
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => DetailText.Text = $"Waiting for Bob: {ex.Message}");
            }

            await Task.Delay(1500);
        }
    }

    private void ApplySnapshot(ActivitySnapshot snapshot)
    {
        StateText.Text = snapshot.State.ToUpperInvariant();
        StateText.Foreground = snapshot.State.Equals("Error", StringComparison.OrdinalIgnoreCase)
            ? System.Windows.Media.Brushes.Firebrick
            : snapshot.State.Equals("Working", StringComparison.OrdinalIgnoreCase)
                ? System.Windows.Media.Brushes.DarkOrange
                : System.Windows.Media.Brushes.ForestGreen;

        ActivityText.Text = snapshot.Activity;
        TargetText.Text = string.IsNullOrWhiteSpace(snapshot.Application) ? string.Empty : snapshot.Application;
        DetailText.Text = snapshot.Detail ?? string.Empty;
        LastActionText.Text = string.IsNullOrWhiteSpace(snapshot.LastAction)
            ? string.Empty
            : $"Last action: {snapshot.LastAction}";
        _startedAt = snapshot.StartedAt;
        _completedAt = snapshot.State.Equals("Completed", StringComparison.OrdinalIgnoreCase)
            || snapshot.State.Equals("Error", StringComparison.OrdinalIgnoreCase)
            ? snapshot.UpdatedAt
            : null;
        UpdateElapsed();
    }

    private void UpdateElapsed()
    {
        var elapsed = (_completedAt ?? DateTimeOffset.UtcNow) - _startedAt;
        ElapsedText.Text = elapsed.TotalHours >= 1
            ? elapsed.ToString(@"h\:mm\:ss")
            : elapsed.ToString(@"mm\:ss");
    }

    private sealed record WindowBounds(double Left, double Top, double Width, double Height);

    private sealed record ActivitySnapshot(
        string State,
        string Activity,
        string? Application,
        string? Detail,
        string? LastAction,
        DateTimeOffset StartedAt,
        DateTimeOffset UpdatedAt);
}
