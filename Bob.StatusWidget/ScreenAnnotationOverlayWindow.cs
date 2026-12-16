using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Controls;

namespace Bob.StatusWidget;

internal sealed class ScreenAnnotationOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private readonly Canvas _canvas = new();
    private int _virtualLeft;
    private int _virtualTop;
    private double _scaleX = 1;
    private double _scaleY = 1;
    private readonly Dictionary<Guid, CancellationTokenSource> _expiryTokens = new();

    public ScreenAnnotationOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        IsHitTestVisible = false;
        Content = _canvas;
        UpdateVirtualScreenBounds();
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
            SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style | WsExTransparent | WsExNoActivate | WsExToolWindow));
        };
    }

    public string Apply(AnnotationCommand command)
    {
        if (command.Type == "status")
            return "Screen annotation overlay is ready.";

        if (command.Type == "clear")
        {
            ClearAnnotations();
            return "All screen annotations cleared.";
        }

        if (!IsVisible)
            Show();
        UpdateVirtualScreenBounds();
        var color = GetBrush(command.Color);
        var id = Guid.NewGuid();
        UIElement element;

        switch (command.Type)
        {
            case "rectangle":
                element = new Rectangle
                {
                    Width = command.C / _scaleX,
                    Height = command.D / _scaleY,
                    Stroke = color,
                    StrokeThickness = 4,
                    Fill = Brushes.Transparent
                };
                var position = ToCanvasPoint(command.A, command.B);
                Canvas.SetLeft(element, position.X);
                Canvas.SetTop(element, position.Y);
                break;

            case "arrow":
                element = CreateArrow(command.A, command.B, command.C, command.D, color);
                break;

            case "label":
                element = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(225, 25, 25, 25)),
                    BorderBrush = color,
                    BorderThickness = new Thickness(2),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 4, 8, 4),
                    Child = new TextBlock
                    {
                        Text = command.Text,
                        Foreground = Brushes.White,
                        FontSize = 18,
                        FontWeight = FontWeights.Bold,
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 420
                    }
                };
                var labelPosition = ToCanvasPoint(command.A, command.B);
                Canvas.SetLeft(element, labelPosition.X);
                Canvas.SetTop(element, labelPosition.Y);
                break;

            default:
                return "Unsupported annotation type.";
        }

        _canvas.Children.Add(element);
        if (command.DurationSeconds > 0)
        {
            var expiry = new CancellationTokenSource();
            _expiryTokens[id] = expiry;
            _ = RemoveAfterDelayAsync(element, id, command.DurationSeconds, expiry.Token);
        }

        return $"Screen {command.Type} annotation displayed.";
    }

    private UIElement CreateArrow(int startX, int startY, int endX, int endY, Brush brush)
    {
        var start = ToCanvasPoint(startX, startY);
        var end = ToCanvasPoint(endX, endY);
        var x1 = start.X;
        var y1 = start.Y;
        var x2 = end.X;
        var y2 = end.Y;
        var group = new Canvas { IsHitTestVisible = false, Width = Width, Height = Height };
        group.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = 4 });
        var angle = Math.Atan2(y2 - y1, x2 - x1);
        var headLength = 18 / ((_scaleX + _scaleY) / 2);
        const double headAngle = Math.PI / 6;
        group.Children.Add(new Line
        {
            X1 = x2, Y1 = y2,
            X2 = x2 - headLength * Math.Cos(angle - headAngle),
            Y2 = y2 - headLength * Math.Sin(angle - headAngle),
            Stroke = brush, StrokeThickness = 4
        });
        group.Children.Add(new Line
        {
            X1 = x2, Y1 = y2,
            X2 = x2 - headLength * Math.Cos(angle + headAngle),
            Y2 = y2 - headLength * Math.Sin(angle + headAngle),
            Stroke = brush, StrokeThickness = 4
        });
        return group;
    }

    private async Task RemoveAfterDelayAsync(UIElement element, Guid id, int seconds, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            await Dispatcher.InvokeAsync(() =>
            {
                _canvas.Children.Remove(element);
                if (_canvas.Children.Count == 0)
                    Hide();
            });
        }
        catch (OperationCanceledException) { }
        finally
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_expiryTokens.Remove(id, out var expiry))
                    expiry.Dispose();
                if (_canvas.Children.Count == 0)
                    Hide();
            });
        }
    }

    private void ClearAnnotations()
    {
        foreach (var expiry in _expiryTokens.Values)
        {
            expiry.Cancel();
            expiry.Dispose();
        }
        _expiryTokens.Clear();
        _canvas.Children.Clear();
        Hide();
    }

    private Point ToCanvasPoint(int screenX, int screenY) =>
        new((screenX - _virtualLeft) / _scaleX, (screenY - _virtualTop) / _scaleY);

    private void UpdateVirtualScreenBounds()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        _scaleX = Math.Max(0.1, dpi.DpiScaleX);
        _scaleY = Math.Max(0.1, dpi.DpiScaleY);
        _virtualLeft = GetSystemMetrics(SmXVirtualScreen);
        _virtualTop = GetSystemMetrics(SmYVirtualScreen);
        var pixelWidth = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var pixelHeight = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        Left = _virtualLeft / _scaleX;
        Top = _virtualTop / _scaleY;
        Width = pixelWidth / _scaleX;
        Height = pixelHeight / _scaleY;
    }

    private static Brush GetBrush(string name) => name switch
    {
        "Orange" => Brushes.Orange,
        "Yellow" => Brushes.Yellow,
        "Green" => Brushes.Lime,
        "Blue" => Brushes.DeepSkyBlue,
        "Cyan" => Brushes.Cyan,
        "Magenta" => Brushes.Magenta,
        "White" => Brushes.White,
        _ => Brushes.Red
    };

    [DllImport("user32.dll", EntryPoint = "GetSystemMetrics")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    internal sealed record AnnotationCommand(
        string Type, int A, int B, int C, int D, string Color, string? Text, int DurationSeconds);
}
