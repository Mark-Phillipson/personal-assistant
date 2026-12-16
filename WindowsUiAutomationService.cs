using System.Diagnostics;

internal sealed class WindowsUiAutomationService
{
    private const int MaxOutputCharacters = 30_000;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);
    private readonly BobActivityService? _activityService;

    public WindowsUiAutomationService(BobActivityService? activityService = null) => _activityService = activityService;

    public string GetSetupStatusText()
    {
        if (!OperatingSystem.IsWindows())
            return "Windows UI Automation is only available on Windows 11 hosts.";
        var executable = ResolveExecutable();
        return IsExecutableAvailable(executable)
            ? $"Windows UI Automation is ready. CLI: {executable}"
            : "Windows UI Automation is not configured. Install Microsoft's free Windows App CLI (winapp) and ensure winapp.exe is on PATH, or set WINAPP_CLI_PATH to its full path. No additional AI subscription is required.";
    }

    public Task<string> InspectApplicationAsync(string application, int depth = 4) => RunUiCommandAsync("inspect", application, depth: depth);
    public Task<string> SearchElementsAsync(string application, string selector, string? controlType = null) => RunUiCommandAsync("search", application, selector, controlType: controlType);
    public Task<string> GetElementValueAsync(string application, string selector) => RunUiCommandAsync("get-value", application, selector);
    public Task<string> InvokeElementAsync(string application, string selector) => RunUiCommandAsync("invoke", application, selector);
    public Task<string> SetElementValueAsync(string application, string selector, string value) => RunUiCommandAsync("set-value", application, selector, value);

    private async Task<string> RunUiCommandAsync(string command, string application, string? selector = null, string? value = null, int depth = 4, string? controlType = null)
    {
        if (!OperatingSystem.IsWindows())
            return "Windows UI Automation is only available on Windows 11 hosts.";
        if (string.IsNullOrWhiteSpace(application))
            return "Specify an application process name or window title.";
        if ((command is "invoke" or "get-value" or "set-value" or "search") && string.IsNullOrWhiteSpace(selector))
            return "A UI element selector is required for this command.";
        if (command == "set-value" && value is null)
            return "A value is required when setting a UI element.";

        var executable = ResolveExecutable();
        if (!IsExecutableAvailable(executable))
            return "The Windows App CLI (winapp.exe) was not found. Install Microsoft's free Windows App CLI and add it to PATH, or set WINAPP_CLI_PATH to its full path.";

        if (_activityService is not null)
        {
            var activity = command switch
            {
                "inspect" => "Inspecting application",
                "search" => "Finding a control",
                "get-value" => "Reading a control",
                "set-value" => "Entering a value",
                "invoke" => "Invoking a control",
                _ => "Using Windows UI Automation"
            };
            await _activityService.SetStatusAsync("Working", activity, application,
                selector is null ? "Reading the application's accessible controls." : $"Target: {selector}", command);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("ui");
        startInfo.ArgumentList.Add(command);
        if (!string.IsNullOrWhiteSpace(selector)) startInfo.ArgumentList.Add(selector);
        if (command == "set-value") startInfo.ArgumentList.Add(value!);
        startInfo.ArgumentList.Add("-a");
        startInfo.ArgumentList.Add(application);
        if (command == "inspect")
        {
            startInfo.ArgumentList.Add("--depth");
            startInfo.ArgumentList.Add(Math.Clamp(depth, 1, 8).ToString());
        }
        if (!string.IsNullOrWhiteSpace(controlType))
        {
            startInfo.ArgumentList.Add("--type");
            startInfo.ArgumentList.Add(controlType);
        }
        startInfo.ArgumentList.Add("--json");

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null) return "Could not start the Windows App CLI.";
            using var timeout = new CancellationTokenSource(CommandTimeout);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var output = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            if (output.Length > MaxOutputCharacters) output = output[..MaxOutputCharacters] + "\n[Output truncated.]";
            return process.ExitCode == 0 ? output.Trim() : $"Windows UI Automation command failed (exit {process.ExitCode}): {output.Trim()}";
        }
        catch (OperationCanceledException)
        {
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
            catch { /* The process may have exited while the timeout was handled. */ }
            return $"Windows UI Automation command timed out after {CommandTimeout.TotalSeconds:0} seconds.";
        }
        catch (Exception ex)
        {
            return $"Windows UI Automation could not complete the request: {ex.Message}";
        }
        finally { process?.Dispose(); }
    }

    private static string ResolveExecutable()
    {
        var configuredPath = Environment.GetEnvironmentVariable("WINAPP_CLI_PATH");
        return string.IsNullOrWhiteSpace(configuredPath) ? "winapp.exe" : configuredPath.Trim().Trim('"');
    }

    private static bool IsExecutableAvailable(string executable)
    {
        if (Path.IsPathRooted(executable)) return File.Exists(executable);
        var path = Environment.GetEnvironmentVariable("PATH");
        return path?.Split(Path.PathSeparator).Any(directory => File.Exists(Path.Combine(directory.Trim('"'), executable))) == true;
    }
}
