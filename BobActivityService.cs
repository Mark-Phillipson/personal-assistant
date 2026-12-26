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
    private readonly object _widgetLaunchLock = new();
    private bool _widgetLaunched;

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
        EnsureWidgetLaunched();
        return WriteSnapshotAsync(snapshot, CancellationToken.None);
    }

    public Task SetReadyAsync()
    {
        _latest = ActivitySnapshot.Idle();
        return WriteSnapshotAsync(_latest, CancellationToken.None);
    }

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

    private void EnsureWidgetLaunched()
    {
        if (_widgetLaunched)
            return;

        lock (_widgetLaunchLock)
        {
            if (!_widgetLaunched)
                _widgetLaunched = TryLaunchWidget();
        }
    }

    private static bool TryLaunchWidget()
    {
        var widgetPath = ResolveWidgetPath();
        if (widgetPath is null)
        {
            Console.Error.WriteLine(
                "[bob.widget] Activity widget was not found. Build Bob.StatusWidget or set BOB_STATUS_WIDGET_PATH to its executable.");
            return false;
        }

        try
        {
            var processName = Path.GetFileNameWithoutExtension(widgetPath);
            foreach (var existingProcess in Process.GetProcessesByName(processName))
            {
                using (existingProcess)
                {
                    if (!existingProcess.HasExited)
                    {
                        Console.WriteLine($"[bob.widget] Activity widget is already running (PID {existingProcess.Id}); reusing it.");
                        return true;
                    }
                }
            }

            var process = Process.Start(new ProcessStartInfo
            {
                FileName = widgetPath,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(widgetPath)!
            });
            if (process is null)
                return false;

            Console.WriteLine($"[bob.widget] Activity widget launched: {widgetPath}");
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[bob.widget] Could not launch activity widget '{widgetPath}': {ex}");
            return false;
        }
    }

    private static string? ResolveWidgetPath()
    {
        var configuredPath = Environment.GetEnvironmentVariable("BOB_STATUS_WIDGET_PATH");
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var expandedPath = Environment.ExpandEnvironmentVariables(configuredPath.Trim().Trim('"'));
            if (File.Exists(expandedPath))
                return Path.GetFullPath(expandedPath);

            Console.Error.WriteLine($"[bob.widget] BOB_STATUS_WIDGET_PATH does not exist: {expandedPath}");
        }

#if DEBUG
        var configurations = new[] { "Debug", "Release" };
#else
        var configurations = new[] { "Release", "Debug" };
#endif
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddAncestorDirectories(roots, AppContext.BaseDirectory, 7);
        AddAncestorDirectories(roots, Environment.CurrentDirectory, 7);

        foreach (var root in roots)
        {
            foreach (var configuration in configurations)
            {
                var candidate = Path.Combine(
                    root, "Bob.StatusWidget", "bin", configuration,
                    "net11.0-windows", "Bob.StatusWidget.exe");
                if (File.Exists(candidate))
                    return candidate;
            }

            var adjacent = Path.Combine(root, "Bob.StatusWidget.exe");
            if (File.Exists(adjacent))
                return adjacent;
        }

        return null;
    }

    private static void AddAncestorDirectories(HashSet<string> directories, string path, int maxDepth)
    {
        var current = new DirectoryInfo(path);
        for (var depth = 0; current is not null && depth < maxDepth; depth++, current = current.Parent)
            directories.Add(current.FullName);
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
