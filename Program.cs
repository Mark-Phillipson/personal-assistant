using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;

EnvironmentSettings.LoadDotEnvIfPresent();

var workingDirectoryEnvFilePath = Path.Combine(Environment.CurrentDirectory, ".env");
var assemblyDirectoryEnvFilePath = Path.Combine(AppContext.BaseDirectory, ".env");

// Ensure ASSISTANT_MODEL comes from the .env configuration file when present,
// so editor/terminal process variables cannot silently override model selection.
var modelFromDotEnv =
    TryReadDotEnvValue(workingDirectoryEnvFilePath, "ASSISTANT_MODEL")
    ?? TryReadDotEnvValue(assemblyDirectoryEnvFilePath, "ASSISTANT_MODEL");

if (!string.IsNullOrWhiteSpace(modelFromDotEnv))
{
    Environment.SetEnvironmentVariable("ASSISTANT_MODEL", modelFromDotEnv.Trim());
}

// Single-instance guard: ensure only one process runs.
// Configure name via ASSISTANT_SINGLE_INSTANCE_MUTEX_NAME env var (optional).
var singleInstanceMutexName = EnvironmentSettings.ReadOptionalString("ASSISTANT_SINGLE_INSTANCE_MUTEX_NAME") ?? "Global\\personal-assistant-single-instance";
System.Threading.Mutex? singleInstanceMutex = null;
try
{
    var createdNew = false;
    singleInstanceMutex = new System.Threading.Mutex(true, singleInstanceMutexName, out createdNew);
    if (!createdNew)
    {
        Console.Error.WriteLine($"Another instance of personal-assistant is already running (mutex='{singleInstanceMutexName}'). Exiting.");
        return;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[single-instance] Failed to create/open mutex '{singleInstanceMutexName}': {ex.Message}. Continuing without single-instance guard.");
    singleInstanceMutex = null;
}

var environmentPersonality = PersonalityProfile.FromEnvironment();
var defaultPersonality = PersonalityProfile.LoadFromEnvironmentOrJson(environmentPersonality);

if (args.Any(arg => string.Equals(arg, "--run-phase3-tests", StringComparison.OrdinalIgnoreCase)))
{
    Console.WriteLine("Running Phase 3 tests...");
    PhaseThreeTestRunner.RunAll();
    return;
}

var assistantTransport = ResolveAssistantTransport(args);
var cliPrompt = ExtractCliPrompt(args);

var gmailService = GmailAssistantService.FromEnvironment();
var calendarService = GoogleCalendarAssistantService.FromEnvironment();
var naturalCommandsService = NaturalCommandsAssistantService.FromEnvironment();
var clipboardService = ClipboardAssistantService.FromEnvironment();
var tickerNotificationService = TickerNotificationService.FromEnvironment();
var dadJokeService = new DadJokeService();
var webBrowserService = WebBrowserAssistantService.FromEnvironment(clipboardService);
var voiceAdminService = VoiceAdminService.FromEnvironment();
var voiceAdminSearchService = VoiceAdminSearchService.FromEnvironment();
var windowsFocusAssistService = WindowsFocusAssistService.FromEnvironment();
var databaseRegistry = DatabaseRegistry.FromEnvironment();
var genericDatabaseService = new GenericDatabaseService(databaseRegistry);
var talonUserDirectoryService = TalonUserDirectoryService.FromEnvironment();
var knownFolderExplorerService = KnownFolderExplorerService.FromEnvironment();
var telegramAttachmentService = TelegramAttachmentService.FromEnvironment();
var podcastSubscriptionsService = PodcastSubscriptionsService.FromEnvironmentOrJson();
var clipboardHistoryService = ClipboardHistoryService.FromEnvironment();
var gitHubTodosService = GitHubTodosService.FromEnvironment();
var telegramChatIdStore = TelegramChatIdStore.FromEnvironment();

// CLI helper: open last 10 clipboard history entries in VS Code
if (args.Any(arg => string.Equals(arg, "--open-clipboard-history", StringComparison.OrdinalIgnoreCase)))
{
    try
    {
        var scriptPath = Path.Combine(Environment.CurrentDirectory, "tools", "open-clipboard-history.ps1");
        if (!File.Exists(scriptPath))
        {
            Console.Error.WriteLine($"[clipboard] Script not found: {scriptPath}");
            Environment.ExitCode = 1;
            return;
        }

        // Prefer pwsh, fall back to powershell
        var started = false;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "pwsh",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                UseShellExecute = false
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            proc?.WaitForExit();
            Environment.ExitCode = proc?.ExitCode ?? 0;
            started = true;
        }
        catch { }

        if (!started)
        {
            var psi2 = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                UseShellExecute = false
            };
            using var proc2 = System.Diagnostics.Process.Start(psi2);
            proc2?.WaitForExit();
            Environment.ExitCode = proc2?.ExitCode ?? 0;
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[clipboard] Failed to run script: {ex.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

// CLI helpers for Gmail auth flows
if (args.Any(arg => string.Equals(arg, "--list-gmail-unread", StringComparison.OrdinalIgnoreCase)))
{
    try
    {
        var listObj = await gmailService.ListUnreadMessagesAsync(10, null, true);
        Console.WriteLine(JsonSerializer.Serialize(listObj, new JsonSerializerOptions { WriteIndented = true }));
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[gmail] Failed to list unread messages: {ex.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Any(arg => string.Equals(arg, "--read-gmail-message", StringComparison.OrdinalIgnoreCase)))
{
    try
    {
        var idx = Array.FindIndex(args, a => string.Equals(a, "--read-gmail-message", StringComparison.OrdinalIgnoreCase));
        string? messageId = null;
        if (idx >= 0 && args.Length > idx + 1) messageId = args[idx + 1];
        if (string.IsNullOrWhiteSpace(messageId))
        {
            Console.Error.WriteLine("[gmail] --read-gmail-message requires a messageId argument.");
            Environment.ExitCode = 1;
            return;
        }
        var detail = await gmailService.ReadMessageAsync(messageId);
        Console.WriteLine(JsonSerializer.Serialize(detail, new JsonSerializerOptions { WriteIndented = true }));
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[gmail] Failed to read message: {ex.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

// CLI helpers for Gmail auth flows
if (args.Any(arg => string.Equals(arg, "--print-gmail-consent-url", StringComparison.OrdinalIgnoreCase)))
{
    try
    {
        var url = await gmailService.GetConsentUrlAsync();
        Console.WriteLine(url);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[gmail.auth] Failed to build consent URL: {ex.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Any(arg => string.Equals(arg, "--start-gmail-auth", StringComparison.OrdinalIgnoreCase)))
{
    try
    {
        await gmailService.StartInteractiveAuthAsync();
        Console.WriteLine("Gmail interactive auth completed (credentials saved to token store).");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[gmail.auth] Interactive auth failed: {ex.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

// CLI helpers for Google Calendar auth flows
if (args.Any(arg => string.Equals(arg, "--start-calendar-auth", StringComparison.OrdinalIgnoreCase)))
{
    try
    {
        await calendarService.StartInteractiveAuthAsync();
        Console.WriteLine("Google Calendar interactive auth completed (credentials saved to token store).");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[calendar.auth] Interactive auth failed: {ex.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Any(arg => string.Equals(arg, "--create-calendar-test-event", StringComparison.OrdinalIgnoreCase)))
{
    try
    {
        var start = new DateTime(2026, 5, 20, 14, 30, 0, DateTimeKind.Unspecified);
        var end = start.AddHours(1);
        var reminders = new List<Google.Apis.Calendar.v3.Data.EventReminder> { new Google.Apis.Calendar.v3.Data.EventReminder { Method = "popup", Minutes = 15 } };
        var ev = await calendarService.CreateEventAsync("User Interview", "Request type: User Interview\nReminder requested: 15 minutes before start", start, end, reminders);
        Console.WriteLine($"Calendar event created: {ev.HtmlLink ?? ev.Id}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[calendar] Failed to create test event: {ex.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

// Initialize pronunciation dictionary service for TTS corrections.
var pronunciationDictionaryPath = EnvironmentSettings.ReadOptionalString("TTS_PRONUNCIATION_DICT_PATH") 
    ?? Path.Combine(Environment.CurrentDirectory, "pronunciation-corrections.json");
var pronunciationService = new PronunciationDictionaryService(pronunciationDictionaryPath);

var textToSpeechService = TextToSpeechService.FromEnvironment(pronunciationService);
var fableRequestMonitorService = FableRequestMonitorService.FromEnvironment(textToSpeechService, tickerNotificationService);

if (args.Any(arg => FableRequestMonitorService.IsTestCommandArgument(arg)))
{
    Console.WriteLine("Running Fable monitor test pass...");
    Console.WriteLine($"Fable monitor configured: {fableRequestMonitorService.IsConfigured}");
    Console.WriteLine($"Fable auto-launch Edge at startup: {FableRequestMonitorService.ShouldAutoLaunchEdgeAtStartup()}");
    Console.WriteLine($"Fable Edge debug port reachable: {FableRequestMonitorService.IsEdgeDebugPortReachable()}");

    var result = await fableRequestMonitorService.MonitorOnceAsync();
    Console.WriteLine($"Fable monitor test result: {result.Message}");
    Console.WriteLine($"Logged in: {result.IsLoggedIn}, available: {result.AvailableRequestCount}");
    Environment.ExitCode = fableRequestMonitorService.IsConfigured && result.IsLoggedIn ? 0 : 1;
    return;
}

Console.WriteLine(databaseRegistry.GetSetupStatusText());
Console.WriteLine($"GenericDatabaseService has {genericDatabaseService.ListSources().Count} source(s) available.");
Console.WriteLine($"Fable monitor configured: {fableRequestMonitorService.IsConfigured}");
Console.WriteLine($"Fable auto-launch Edge at startup: {FableRequestMonitorService.ShouldAutoLaunchEdgeAtStartup()}");
Console.WriteLine($"Fable Edge debug port reachable: {FableRequestMonitorService.IsEdgeDebugPortReachable()}");

var computerToolsService = new ComputerToolsService();
var desktopAutomationService = new DesktopAutomationService();
var bobActivityService = new BobActivityService();
var windowsUiAutomationService = new WindowsUiAutomationService(bobActivityService);
var screenAnnotationService = new ScreenAnnotationService();
var assistantTools = AssistantToolsFactory.Build(gmailService, calendarService, naturalCommandsService, clipboardService, tickerNotificationService, dadJokeService, webBrowserService, voiceAdminService, voiceAdminSearchService, windowsFocusAssistService, genericDatabaseService, talonUserDirectoryService, knownFolderExplorerService, podcastSubscriptionsService, clipboardHistoryService, gitHubTodosService, computerToolsService, desktopAutomationService, windowsUiAutomationService, screenAnnotationService);

if (args.Any(arg => string.Equals(arg, "--desktop-tools-smoke", StringComparison.OrdinalIgnoreCase)))
{
    await RunDesktopAutomationSmokeTestAsync();
    return;
}

if (args.Any(arg => string.Equals(arg, "--computer-tools-smoke", StringComparison.OrdinalIgnoreCase)))
{
    await RunComputerToolsSmokeTestAsync();
    return;
}

await using var copilotClient = new CopilotClient(new CopilotClientOptions
{
    Mode = CopilotClientMode.CodingAgent,
    // Preserve the v1 process-isolation model; v2 otherwise defaults to in-process hosting.
    Runtime = RuntimeConnection.ForSpawnedStdio()
});

// Start the runtime explicitly so diagnostics run before the first Telegram session is created.
await copilotClient.StartAsync();

try
{
#pragma warning disable MCPSDK001 // Model discovery is currently exposed as an experimental SDK RPC.
    var availableModels = await copilotClient.Rpc.Models.ListAsync(
        new Microsoft.Copilot.Rpc.ModelsListRequest());
#pragma warning restore MCPSDK001

    Console.WriteLine(
        $"[copilot.models] Available models: {JsonSerializer.Serialize(availableModels)}");
}
catch (Exception ex)
{
    // Model discovery is diagnostic only; don't prevent Bob from starting if it fails.
    Console.Error.WriteLine($"[copilot.models.error] Could not list available models: {ex.Message}");
}

await using var webBrowserDisposable = webBrowserService;

// Load pronunciation corrections from dictionary file on startup.
await pronunciationService.LoadFromFileAsync(default);

// Remove duplicate clipboard history entries on startup
await clipboardHistoryService.RemoveDuplicateEntriesAsync(default);

// Cleanup old clipboard history entries on startup
await clipboardHistoryService.CleanupOldEntriesAsync(default);

// Start clipboard monitor for recording manual copy events
clipboardHistoryService.StartMonitoring();

using var appCancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    appCancellation.Cancel();
};

if (fableRequestMonitorService.IsConfigured && FableRequestMonitorService.ShouldAutoLaunchEdgeAtStartup())
{
    try
    {
        await FableRequestMonitorService.EnsureEdgeBrowserDebugSessionIsAvailableAsync(appCancellation.Token);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[fable.monitor] startup Edge helper launch failed: {ex.Message}");
    }
}

// The default is intentionally disabled to prevent a stray Edge debug session from opening on app startup.
// If you want this behavior, set FABLE_AUTO_LAUNCH_EDGE=true explicitly.

_ = bobActivityService.RunServerAsync(appCancellation.Token);
BobActivityService.TryLaunchWidget();
await bobActivityService.SetReadyAsync();

using var apiServerCancellation = new CancellationTokenSource();
var apiServerTask = CommandApiServer.StartAsync(
    apiServerCancellation.Token,
    aiFallback: (command, deviceName, ct) => HandleAndroidCompanionFallbackAsync(
        command,
        deviceName,
        ct,
        copilotClient,
        assistantTools,
        defaultPersonality,
        telegramChatIdStore,
        bobActivityService));

try
{
    if (assistantTransport == "cli")
    {
        await RunCliAsync(
            copilotClient,
            assistantTools,
            defaultPersonality,
            dadJokeService,
            telegramChatIdStore,
            textToSpeechService,
            tickerNotificationService,
            cliPrompt,
            appCancellation.Token);
    }
    else
    {
        await RunTelegramAsync(
            copilotClient,
            assistantTools,
            defaultPersonality,
            environmentPersonality,
            gmailService,
            calendarService,
            naturalCommandsService,
            clipboardService,
            dadJokeService,
            webBrowserService,
            voiceAdminService,
            voiceAdminSearchService,
            talonUserDirectoryService,
            knownFolderExplorerService,
            telegramAttachmentService,
            podcastSubscriptionsService,
            clipboardHistoryService,
            telegramChatIdStore,
            fableRequestMonitorService,
            textToSpeechService,
            pronunciationService,
            tickerNotificationService,
            appCancellation.Token);
    }
}
finally
{
    clipboardHistoryService.StopMonitoring();
    apiServerCancellation.Cancel();
    try
    {
        await apiServerTask;
    }
    catch (OperationCanceledException)
    {
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[command-api] shutdown error: {ex.Message}");
    }

    if (singleInstanceMutex != null)
    {
        try { singleInstanceMutex.ReleaseMutex(); } catch { }
        try { singleInstanceMutex.Dispose(); } catch { }
    }
}

static async Task RunDesktopAutomationSmokeTestAsync()
{
    var service = new DesktopAutomationService();

    Console.WriteLine("=== desktop control status ===");
    Console.WriteLine(service.GetSetupStatusText());

    Console.WriteLine("=== active window ===");
    Console.WriteLine(await service.GetActiveWindowAsync());

    Console.WriteLine("=== visible windows ===");
    Console.WriteLine(await service.ListWindowsAsync(10));
}

static async Task RunComputerToolsSmokeTestAsync()
{
    var smokeDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".assistant-computer-tools-smoke");
    Directory.CreateDirectory(smokeDir);

    var alphaFile = Path.Combine(smokeDir, "Axxonlab_Alpha.pdf");
    var betaFile = Path.Combine(smokeDir, "Axxonlab_Beta.txt");
    var otherFile = Path.Combine(smokeDir, "Other_Report.txt");

    await File.WriteAllTextAsync(alphaFile, "alpha pdf content");
    await File.WriteAllTextAsync(betaFile, "beta text content");
    await File.WriteAllTextAsync(otherFile, "other content");

    var service = new ComputerToolsService();

    Console.WriteLine("=== list files ===");
    Console.WriteLine(await service.ListFilesAtPathAsync(smokeDir, 10, "computer-tools-smoke"));

    Console.WriteLine("=== search files ===");
    Console.WriteLine(await service.SearchFilesAtPathAsync(smokeDir, "Axxonlab*", 10, "computer-tools-smoke"));

    Console.WriteLine("=== open folder ===");
    Console.WriteLine(await service.OpenFolderAtPathAsync(smokeDir, "computer-tools-smoke"));

    Console.WriteLine("=== open file ===");
    Console.WriteLine(await service.OpenFileAtPathAsync(betaFile));

    Console.WriteLine("=== notify user ===");
    Console.WriteLine(await service.NotifyUserAsync("Computer tools smoke test complete."));
}

static string ResolveAssistantTransport(string[] args)
{
    if (args.Any(arg => string.Equals(arg, "--cli", StringComparison.OrdinalIgnoreCase)))
    {
        return "cli";
    }

    if (args.Any(arg => string.Equals(arg, "--telegram", StringComparison.OrdinalIgnoreCase)))
    {
        return "telegram";
    }

    var configuredTransport = Environment.GetEnvironmentVariable("ASSISTANT_TRANSPORT")?.Trim();
    if (string.Equals(configuredTransport, "cli", StringComparison.OrdinalIgnoreCase))
    {
        return "cli";
    }

    return "telegram";
}

static string ExtractCliPrompt(string[] args)
{
    var cliIndex = Array.FindIndex(args, arg => string.Equals(arg, "--cli", StringComparison.OrdinalIgnoreCase));
    if (cliIndex < 0)
    {
        return string.Empty;
    }

    if (cliIndex >= args.Length - 1)
    {
        return string.Empty;
    }

    return string.Join(' ', args[(cliIndex + 1)..]).Trim();
}

static async Task RunCliAsync(
    CopilotClient copilotClient,
    ICollection<AIFunctionDeclaration> assistantTools,
    PersonalityProfile defaultPersonality,
    DadJokeService dadJokeService,
    TelegramChatIdStore telegramChatIdStore,
    TextToSpeechService textToSpeechService,
    TickerNotificationService tickerNotificationService,
    string prompt,
    CancellationToken cancellationToken)
{
    if (string.IsNullOrWhiteSpace(prompt))
    {
        Console.Error.WriteLine("Usage: personal-assistant --cli \"<prompt>\"");
        Console.Error.WriteLine("Example: personal-assistant --cli \"bob please play Ukraine the latest podcast\"");
        Environment.ExitCode = 2;
        return;
    }

    var telegramToken = EnvironmentSettings.ReadOptionalString("TELEGRAM_BOT_TOKEN");
    var storedChatId = telegramToken is not null ? await telegramChatIdStore.LoadAsync() : null;
    using var telegram = storedChatId.HasValue && telegramToken is not null
        ? new TelegramApiClient(telegramToken)
        : null;

    // Echo the recognized command to Telegram so the user can confirm speech recognition.
    if (telegram is not null && storedChatId.HasValue)
    {
        await telegram.SendMessageInChunksAsync(storedChatId.Value, $"🎤 <b>Voice command:</b> {System.Net.WebUtility.HtmlEncode(prompt)}", cancellationToken);
    }
    // TTS-only CLI smoke test.
    if (string.Equals(prompt.Trim(), "tts test", StringComparison.OrdinalIgnoreCase))
    {
        var testPhrase = "This is a text to speech test phrase. You should hear it on your default Windows audio device.";
        Console.WriteLine("Running TTS test...");

        try
        {
            Console.WriteLine("TTS test: calling TrySpeakPreviewAsync...");
            await textToSpeechService.TrySpeakPreviewAsync(testPhrase, cancellationToken);
            Console.WriteLine("TTS test completed: spoken phrase invoked.");
            Console.WriteLine("TTS test: Completed internal TTS call.");

            if (telegram is not null && storedChatId.HasValue)
            {
                await telegram.SendMessageInChunksAsync(storedChatId.Value, "🗣️ TTS test completed. Check your headphones.", cancellationToken);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"TTS test error: {ex.Message}");
            Console.WriteLine(ex.ToString());
            if (telegram is not null && storedChatId.HasValue)
            {
                await telegram.SendMessageInChunksAsync(storedChatId.Value, $"⚠️ TTS test failed: {ex.Message}", cancellationToken);
            }
        }

        return;
    }
    // Shortcut: handle dad joke requests locally without going through the Copilot toolchain.
    if (Regex.IsMatch(prompt, "\\bdad\\s*joke\\b", RegexOptions.IgnoreCase))
    {
        var termMatch = Regex.Match(prompt, "\\bdad\\s*joke(?:\\s*(?:about|on|of)\\s+(.+))?$", RegexOptions.IgnoreCase);
        var term = termMatch.Success && termMatch.Groups.Count > 1 ? termMatch.Groups[1].Value.Trim() : null;
        var joke = await dadJokeService.GetJokeAsync(string.IsNullOrWhiteSpace(term) ? null : term, cancellationToken);
        Console.WriteLine(joke);
        if (telegram is not null && storedChatId.HasValue)
        {
            await telegram.SendMessageInChunksAsync(storedChatId.Value, joke, cancellationToken);
        }
        try
        {
            await textToSpeechService.TrySpeakPreviewAsync(joke, cancellationToken, true);
        }
        catch (Exception ttsEx)
        {
            Console.Error.WriteLine($"[tts.error] CLI dad joke speak failed: {ttsEx.Message}");
        }
        return;
    }

    if (FableRequestMonitorService.IsFableCheckRequest(prompt))
    {
        var fableService = FableRequestMonitorService.FromEnvironment(textToSpeechService, tickerNotificationService);
        var result = await fableService.MonitorOnceAsync(cancellationToken);
        var response = result.Message;

        Console.WriteLine(response);
        if (telegram is not null && storedChatId.HasValue)
        {
            await telegram.SendMessageInChunksAsync(storedChatId.Value, response, cancellationToken);
        }

        try
        {
            await textToSpeechService.TrySpeakPreviewAsync(response, cancellationToken, true);
        }
        catch (Exception ttsEx)
        {
            Console.Error.WriteLine($"[tts.error] CLI Fable check speak failed: {ttsEx.Message}");
        }

        return;
    }

    var session = await CreateConfiguredSessionAsync(copilotClient, assistantTools, defaultPersonality);

    try
    {
        var assistantReply = await session.SendAndWaitAsync(new MessageOptions { Prompt = prompt }, cancellationToken: cancellationToken);
        var content = assistantReply?.Data.Content?.Trim();

        if (string.IsNullOrWhiteSpace(content))
        {
            Console.WriteLine("I could not generate a response. Please try again.");
            Environment.ExitCode = 1;
            return;
        }

        content = Regex.Replace(
            content,
            "(?im)^\\s*out(?:\\s+.+)?\\s*$",
            $"Out {SystemPromptBuilder.GetConfiguredModel()}");

        Console.WriteLine(content);
        if (telegram is not null && storedChatId.HasValue)
        {
            await telegram.SendMessageInChunksAsync(storedChatId.Value, content, cancellationToken);
        }

        try
        {
            // CLI mode is typically triggered by voice commands (Talon/bob flow), so always run TTS.
            // If you want to make this optional, use an env var or explicit command.
            const bool forceTts = true;
            Console.Error.WriteLine($"[tts.info] CLI chat response will be spoken (if TTS enabled or forced={forceTts}).");
            await textToSpeechService.TrySpeakPreviewAsync(content, cancellationToken, forceTts);
        }
        catch (Exception ttsEx)
        {
            Console.Error.WriteLine($"[tts.error] CLI speak failed: {ttsEx.Message}");
        }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        Console.Error.WriteLine("CLI request canceled.");
        Environment.ExitCode = 130;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[copilot.cli.error] {ex.Message}");
        Environment.ExitCode = 1;
    }
    finally
    {
        await session.DisposeAsync();
    }
}

    
static async Task RunTelegramAsync(
    CopilotClient copilotClient,
    ICollection<AIFunctionDeclaration> assistantTools,
    PersonalityProfile defaultPersonality,
    PersonalityProfile environmentPersonality,
    GmailAssistantService gmailService,
    GoogleCalendarAssistantService calendarService,
    NaturalCommandsAssistantService naturalCommandsService,
    ClipboardAssistantService clipboardService,
    DadJokeService dadJokeService,
    WebBrowserAssistantService webBrowserService,
    VoiceAdminService voiceAdminService,
    VoiceAdminSearchService voiceAdminSearchService,
    TalonUserDirectoryService talonUserDirectoryService,
    KnownFolderExplorerService knownFolderExplorerService,
    TelegramAttachmentService telegramAttachmentService,
    PodcastSubscriptionsService podcastSubscriptionsService,
    ClipboardHistoryService clipboardHistoryService,
    TelegramChatIdStore telegramChatIdStore,
    FableRequestMonitorService fableRequestMonitorService,
    TextToSpeechService textToSpeechService,
    PronunciationDictionaryService pronunciationService,
    TickerNotificationService tickerNotificationService,
    CancellationToken cancellationToken)
{
    var telegramToken = EnvironmentSettings.Require("TELEGRAM_BOT_TOKEN");
    var pollTimeoutSeconds = EnvironmentSettings.ReadInt("TELEGRAM_POLL_TIMEOUT_SECONDS", fallback: 25, min: 1, max: 50);
    var receiveBackoffSeconds = EnvironmentSettings.ReadInt("TELEGRAM_ERROR_BACKOFF_SECONDS", fallback: 3, min: 1, max: 30);

    using var telegram = new TelegramApiClient(telegramToken);
    var developerTipsService = new DeveloperTipsService(textToSpeechService, telegram);
    // Start background announcer (runs until cancellation)
    _ = Task.Run(() => developerTipsService.StartAsync(cancellationToken));
    if (fableRequestMonitorService.IsConfigured)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await fableRequestMonitorService.StartAsync(
                    cancellationToken,
                    async (result, ct) =>
                    {
                        if (!result.HasAvailableRequests)
                        {
                            return;
                        }

                        var currentChatId = await telegramChatIdStore.LoadAsync();
                        if (currentChatId.HasValue)
                        {
                            await telegram.SendMessageInChunksAsync(currentChatId.Value, result.Message, ct);
                        }
                    });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[fable.monitor] background monitor failed: {ex.Message}");
            }
        }, cancellationToken);
    }
    var sessions = new ConcurrentDictionary<long, CopilotSession>();
    var conversationHistories = new ConcurrentDictionary<long, List<string>>();
    var personalityProfiles = new ConcurrentDictionary<long, PersonalityProfile>();

    Console.WriteLine("Telegram Copilot assistant started. Press Ctrl+C to stop.");
    Console.WriteLine($"Gmail tools: {(gmailService.IsConfigured ? "configured" : "not configured")}.");
    Console.WriteLine($"NaturalCommands: {(naturalCommandsService.IsConfigured ? "configured" : "not configured")}.");
    Console.WriteLine($"Clipboard: {(clipboardService.IsSupported ? "configured" : "not supported on this host")}.");
    Console.WriteLine($"ClipboardHistory: {clipboardHistoryService.GetSetupStatusText()}");
    Console.WriteLine($"VoiceAdmin: {(voiceAdminService.IsConfigured ? "configured" : "not configured")}.");
    Console.WriteLine($"VoiceAdminSearch: {(voiceAdminSearchService.IsConfigured ? "configured" : "not configured")}.");
    Console.WriteLine($"TalonUserDir: {(talonUserDirectoryService.DirectoryExists ? "configured" : "not found")}. Root: {talonUserDirectoryService.RootPath}");
    Console.WriteLine($"KnownFolderExplorer: {knownFolderExplorerService.GetSetupStatusText()}");
    Console.WriteLine($"TelegramAttachments: Root={telegramAttachmentService.RootPath} MaxBytes={telegramAttachmentService.MaxAttachmentBytes}.");
    Console.WriteLine($"Podcasts: {podcastSubscriptionsService.GetSetupStatusText()}");

    long? nextOffset = null;

    try
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            IReadOnlyList<TelegramUpdate> updates;

            try
            {
                updates = await telegram.GetUpdatesAsync(nextOffset, pollTimeoutSeconds, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[telegram.receive.error] {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(receiveBackoffSeconds), cancellationToken);
                continue;
            }

            foreach (var update in updates)
            {
                nextOffset = update.UpdateId + 1;

                if (update.Message is not { } incomingMessage)
                {
                    continue;
                }

                var incomingText = incomingMessage.Text?.Trim() ?? incomingMessage.Caption?.Trim() ?? string.Empty;
                var hasAttachment = incomingMessage.Document is not null || (incomingMessage.Photo?.Count ?? 0) > 0;

                if (string.IsNullOrWhiteSpace(incomingText) && !hasAttachment)
                {
                    continue;
                }

                await telegramChatIdStore.SaveAsync(incomingMessage.Chat.Id);

                    try
                    {
                        await TelegramMessageHandler.HandleAsync(
                            incomingMessage,
                            incomingText,
                            telegram,
                            telegramAttachmentService,
                            copilotClient,
                            sessions,
                            personalityProfiles,
                            assistantTools,
                            defaultPersonality,
                            environmentPersonality,
                            gmailService,
                            calendarService,
                            naturalCommandsService,
                            clipboardService,
                            tickerNotificationService,
                            dadJokeService,
                            webBrowserService,
                            voiceAdminService,
                            GitHubTodosService.FromEnvironment(),
                            podcastSubscriptionsService,
                            clipboardHistoryService,
                            textToSpeechService,
                            pronunciationService,
                            knownFolderExplorerService,
                            conversationHistories,
                            developerTipsService,
                            cancellationToken);
                    }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[telegram.handle.error] update={update.UpdateId} chat={incomingMessage.Chat.Id} {ex}");
                }
            }
        }
    }
    finally
    {
        foreach (var session in sessions.Values)
        {
            await session.DisposeAsync();
        }
    }
}

var debugLogPath = Path.Combine(AppContext.BaseDirectory, "assistant-cli-debug.log");

static async Task<CopilotSession> CreateConfiguredSessionAsync(
    CopilotClient copilotClient,
    ICollection<AIFunctionDeclaration> assistantTools,
    PersonalityProfile profile)
{
    var configuredModel = SystemPromptBuilder.GetConfiguredModel();
    var session = await copilotClient.CreateSessionAsync(new CreateSessionOptions
    {
        Permissions = new SessionPermissionOptions { OnRequest = PermissionHandler.ApproveAll },
        Model = configuredModel,
        Tools = new SessionToolOptions { Definitions = assistantTools },
        SystemMessage = new SystemMessageConfig
        {
            Content = SystemPromptBuilder.Build(profile)
        }
    });

    await ModelSelectionGuard.EnsureSessionUsesConfiguredModelAsync(
        session,
        configuredModel,
        context: "cli",
        CancellationToken.None);

    return session;
}

static async Task<CommandApiServer.AiFallbackResponse> HandleAndroidCompanionFallbackAsync(
    string command,
    string? deviceName,
    CancellationToken cancellationToken,
    CopilotClient copilotClient,
    ICollection<AIFunctionDeclaration> assistantTools,
    PersonalityProfile defaultPersonality,
    TelegramChatIdStore telegramChatIdStore,
    BobActivityService bobActivityService)
{
    var startedAt = DateTimeOffset.UtcNow;
    await bobActivityService.SetStatusAsync(
        "Working",
        "Understanding voice command",
        detail: command.Length > 180 ? command[..180] + "…" : command,
        startedAt: startedAt);

    var telegramToken = EnvironmentSettings.ReadOptionalString("TELEGRAM_BOT_TOKEN");
    var storedChatId = telegramToken is not null ? await telegramChatIdStore.LoadAsync() : null;
    using var telegram = storedChatId.HasValue && telegramToken is not null
        ? new TelegramApiClient(telegramToken)
        : null;

    if (telegram is not null && storedChatId.HasValue)
    {
        await telegram.SendMessageInChunksAsync(
            storedChatId.Value,
            string.Equals(deviceName, "Talon", StringComparison.OrdinalIgnoreCase)
                ? $"🎤 <b>Voice command via Bob:</b> {System.Net.WebUtility.HtmlEncode(command)}"
                : $"📱 <b>Android command:</b> {System.Net.WebUtility.HtmlEncode(command)}",
            cancellationToken);
    }

    var deviceActions = new List<CommandApiServer.CommandAction>();
    var trackedToolCalls = new HashSet<string>(StringComparer.Ordinal);
    var syncRoot = new object();
    string? _lastCompletedTool = null;
    string? lastStartedTool = null;

    var session = await CreateConfiguredSessionAsync(copilotClient, assistantTools, defaultPersonality);
    using var errorSubscription = session.On<SessionErrorEvent>(error =>
    {
        // Session errors can be transient, including upstream model timeouts.
        // Keep technical details in the diagnostic log, not in the user-facing widget.
        var message = error.Data?.Message ?? "The Copilot session reported an unspecified error.";
        Console.Error.WriteLine($"[copilot.session.error] {message}");
        _ = bobActivityService.SetStatusAsync(
            "Working",
            "Still working",
            detail: "Bob is processing your request.",
            lastAction: lastStartedTool);
    });

    using var startSubscription = session.On<ToolExecutionStartEvent>(start =>
    {
        var toolName = start.Data?.ToolName;
        if (string.IsNullOrWhiteSpace(toolName))
            return;

        lastStartedTool = toolName;
        _ = bobActivityService.SetStatusAsync(
            "Working",
            $"Using {toolName}",
            detail: "Bob is carrying out an action.",
            lastAction: _lastCompletedTool);
        
        if (string.Equals(toolName, "execute_device_action", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(start.Data?.ToolCallId))
        {
            lock (syncRoot)
            {
                trackedToolCalls.Add(start.Data.ToolCallId);
            }
        }
    });

    using var completeSubscription = session.On<ToolExecutionCompleteEvent>(complete =>
    {
        var toolName = lastStartedTool ?? "Tool action";
        _lastCompletedTool = toolName;
        _ = bobActivityService.SetStatusAsync(
            "Working",
            "Processing results",
            detail: complete.Data?.Success == true ? $"{toolName} completed." : $"{toolName} did not complete successfully.",
            lastAction: toolName);

        if (complete.Data is null || !complete.Data.Success || string.IsNullOrWhiteSpace(complete.Data.ToolCallId))
            return;

        lock (syncRoot)
        {
            if (!trackedToolCalls.Contains(complete.Data.ToolCallId))
                return;
        }

        if (TryExtractDeviceActions(complete.Data.Result, out var extractedActions))
        {
            lock (syncRoot)
            {
                deviceActions.AddRange(extractedActions);
            }
        }
    });

    try
    {
        var reply = await session.SendAndWaitAsync(new MessageOptions { Prompt = command }, cancellationToken: cancellationToken);
        var content = reply?.Data.Content?.Trim();
        List<CommandApiServer.CommandAction> actionsSnapshot;

        lock (syncRoot)
        {
            if (string.IsNullOrWhiteSpace(content) && deviceActions.Count > 0)
            {
                content = "Prepared an action for your phone.";
            }

            content ??= "No response from assistant.";
            actionsSnapshot = [.. deviceActions];
        }

        if (telegram is not null && storedChatId.HasValue)
        {
            await telegram.SendMessageInChunksAsync(storedChatId.Value, content, cancellationToken);
        }

        Console.WriteLine($"[command-api] AI response sent to Telegram: {content[..Math.Min(80, content.Length)]}... | Copilot actions: {actionsSnapshot.Count}");
        await bobActivityService.SetCompletedAsync(content.Length > 180 ? content[..180] + "…" : content);
        return new CommandApiServer.AiFallbackResponse(content, actionsSnapshot, true);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        await bobActivityService.SetStatusAsync("Waiting", "Command cancelled", detail: "The voice command was cancelled.", lastAction: _lastCompletedTool);
        throw;
    }
    catch (Exception ex)
    {
        // Keep the detailed failure in logs; do not expose model timeout text in the widget.
        Console.Error.WriteLine($"[copilot.command.error] {ex}");
        await bobActivityService.SetStatusAsync(
            "Ready",
            "Waiting for a command",
            detail: "Bob is ready for another command.",
            lastAction: _lastCompletedTool);
        throw;
    }
    finally
    {
        await session.DisposeAsync();
    }
}

static bool TryExtractDeviceActions(
    ToolExecutionCompleteResult? result,
    out List<CommandApiServer.CommandAction> actions)
{
    actions = [];

    if (result is null)
    {
        return false;
    }

    foreach (var payload in EnumerateToolResultPayloads(result))
    {
        if (TryParseDeviceActionPayload(payload, out var action))
        {
            actions.Add(action);
        }
    }

    return actions.Count > 0;
}

static IEnumerable<string> EnumerateToolResultPayloads(ToolExecutionCompleteResult result)
{
    if (!string.IsNullOrWhiteSpace(result.Content))
    {
        yield return result.Content;
    }

    if (!string.IsNullOrWhiteSpace(result.DetailedContent)
        && !string.Equals(result.DetailedContent, result.Content, StringComparison.Ordinal))
    {
        yield return result.DetailedContent;
    }

    if (result.Contents is null)
    {
        yield break;
    }

    foreach (var item in result.Contents)
    {
        switch (item)
        {
            case ToolExecutionCompleteContentText textItem when !string.IsNullOrWhiteSpace(textItem.Text):
                yield return textItem.Text;
                break;

            case ToolExecutionCompleteContentResource resourceItem when resourceItem.Resource is not null:
                yield return JsonSerializer.Serialize(resourceItem.Resource);
                break;
        }
    }
}

static bool TryParseDeviceActionPayload(string payload, out CommandApiServer.CommandAction action)
{
    action = null!;

    if (string.IsNullOrWhiteSpace(payload))
    {
        return false;
    }

    try
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!document.RootElement.TryGetProperty("actionType", out var actionTypeElement)
            || actionTypeElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var actionType = actionTypeElement.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(actionType))
        {
            return false;
        }

        Dictionary<string, string>? parameters = null;
        if (document.RootElement.TryGetProperty("parameters", out var parametersElement)
            && parametersElement.ValueKind == JsonValueKind.Object)
        {
            parameters = [];
            foreach (var property in parametersElement.EnumerateObject())
            {
                parameters[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.ToString();
            }
        }

        action = new CommandApiServer.CommandAction(actionType, parameters);
        return true;
    }
    catch (JsonException)
    {
        return false;
    }
}

static string? TryReadDotEnvValue(string envFilePath, string key)
{
    if (!File.Exists(envFilePath))
    {
        return null;
    }

    foreach (var rawLine in File.ReadLines(envFilePath))
    {
        var line = rawLine.Trim();
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
        {
            continue;
        }

        if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
        {
            line = line[7..].TrimStart();
        }

        var separatorIndex = line.IndexOf('=');
        if (separatorIndex <= 0)
        {
            continue;
        }

        var parsedKey = line[..separatorIndex].Trim();
        if (!parsedKey.Equals(key, StringComparison.Ordinal))
        {
            continue;
        }

        var parsedValue = line[(separatorIndex + 1)..].Trim();

        if (parsedValue.Length >= 2
            && ((parsedValue.StartsWith('"') && parsedValue.EndsWith('"'))
                || (parsedValue.StartsWith('\'') && parsedValue.EndsWith('\''))))
        {
            parsedValue = parsedValue[1..^1];
        }

        return parsedValue;
    }

    return null;
}
