using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

internal sealed class BobActivityService
{
    public const string DefaultPipeName = "BobActivityStatus";
    private readonly string _pipeName;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private NamedPipeServerStream? _pipe;
    private ActivitySnapshot _latest = ActivitySnapshot.Idle();

    public BobActivityService(string? pipeName = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
    }

    public async Task RunServerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var pipe = new NamedPipeServerStream(
                _pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken);
                _pipe = pipe;
                await WriteSnapshotAsync(_latest, cancellationToken);

                while (pipe.IsConnected && !cancellationToken.IsCancellationRequested)
                    await Task.Delay(500, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException)
            {
                // The widget disconnected; wait for its next connection.
            }
            finally
            {
                _pipe = null;
            }
        }
    }

    public Task SetStatusAsync(
        string state,
        string activity,
        string? application = null,
        string? detail = null,
        string? lastAction = null,
        DateTimeOffset? startedAt = null)
    {
        var snapshot = new ActivitySnapshot(
            state,
            activity,
            application,
            detail,
            lastAction,
            startedAt ?? _latest.StartedAt,
            DateTimeOffset.UtcNow);

        _latest = snapshot;
        return WriteSnapshotAsync(snapshot, CancellationToken.None);
    }

    public Task SetReadyAsync() =>
        SetStatusAsync("Ready", "Waiting for a command", detail: "Bob is ready.");

    public Task SetCompletedAsync(string detail) =>
        SetStatusAsync("Completed", "Task completed", detail: detail, lastAction: _latest.LastAction);

    private async Task WriteSnapshotAsync(ActivitySnapshot snapshot, CancellationToken cancellationToken)
    {
        var pipe = _pipe;
        if (pipe is null)
            return;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (!pipe.IsConnected)
                return;

            var json = JsonSerializer.Serialize(snapshot) + "\n";
            var bytes = Encoding.UTF8.GetBytes(json);
            await pipe.WriteAsync(bytes, cancellationToken);
            await pipe.FlushAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _pipe = null;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public static void TryLaunchWidget()
    {
        var widgetPath = Environment.GetEnvironmentVariable("BOB_STATUS_WIDGET_PATH");
        if (string.IsNullOrWhiteSpace(widgetPath) || !File.Exists(widgetPath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = widgetPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[bob.widget] Could not launch activity widget: {ex.Message}");
        }
    }

    private sealed record ActivitySnapshot(
        string State,
        string Activity,
        string? Application,
        string? Detail,
        string? LastAction,
        DateTimeOffset StartedAt,
        DateTimeOffset UpdatedAt)
    {
        public static ActivitySnapshot Idle() =>
            new("Ready", "Waiting for a command", null, "Bob is ready.", null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }
}
