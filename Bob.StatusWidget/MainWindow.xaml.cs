using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Bob.StatusWidget;

public partial class MainWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private readonly DispatcherTimer _elapsedTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private DateTimeOffset? _completedAt;
    private bool _isCompact;
    private readonly ScreenAnnotationOverlayWindow _annotationOverlay = new();
    private readonly ScreenAnnotationPipeServer _annotationPipeServer = new();
    private readonly CancellationTokenSource _annotationCancellation = new();

    public MainWindow()
    {
        InitializeComponent();
        _elapsedTimer.Tick += (_, _) => UpdateElapsed();
        _elapsedTimer.Start();
        Loaded += async (_, _) =>
        {
            _ = _annotationPipeServer.RunAsync(_annotationOverlay, _annotationCancellation.Token);
            await ListenForBobAsync();
        };
        Closed += (_, _) => _annotationCancellation.Cancel();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style | WsExNoActivate | WsExToolWindow));
    }

    private void CompactToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _isCompact = !_isCompact;
        var visibility = _isCompact ? Visibility.Collapsed : Visibility.Visible;

        ActivityText.Visibility = visibility;
        DetailsPanel.Visibility = visibility;
        ElapsedPanel.Visibility = visibility;

        WidgetBorder.Padding = _isCompact ? new Thickness(8) : new Thickness(14);
        Height = _isCompact ? 78 : 230;
        MinHeight = _isCompact ? 70 : 210;
        CompactToggleButton.Content = _isCompact ? "Restore" : "Minimise";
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
            ? elapsed.ToString(@"h\\:mm\\:ss")
            : elapsed.ToString(@"mm\\:ss");
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private sealed record ActivitySnapshot(
        string State,
        string Activity,
        string? Application,
        string? Detail,
        string? LastAction,
        DateTimeOffset StartedAt,
        DateTimeOffset UpdatedAt);
}