using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Net;
using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;

internal static class TelegramMessageHandler
{
    private static readonly ConcurrentDictionary<long, string> SessionToolSignatures = new();
    private record ProposedTodo(string Title, string? Body, string? Label);
    private static readonly ConcurrentDictionary<long, ProposedTodo> PendingTodoProposals = new();
    private static readonly object FableServiceLock = new();
    private static FableRequestMonitorService? SharedFableMonitorService;

    private static FableRequestMonitorService GetOrCreateFableMonitorService(
        TextToSpeechService textToSpeechService,
        TickerNotificationService tickerNotificationService)
    {
        lock (FableServiceLock)
        {
            SharedFableMonitorService ??= FableRequestMonitorService.FromEnvironment(textToSpeechService, tickerNotificationService);
            return SharedFableMonitorService;
        }
    }

    private static async Task<string> BuildFableFailureMessageAsync(Exception ex, CancellationToken cancellationToken)
    {
        var diagnostics = await FableRequestMonitorService.GetAttachDiagnosticsAsync(cancellationToken);
        return $"Fable check failed: {ex.Message}\n\n{diagnostics}";
    }

    private static string NormalizeEventText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        // Decode any HTML entities that may be present in calendar event summaries/descriptions
        // (Google Calendar sometimes returns HTML-encoded content).
        var decoded = WebUtility.HtmlDecode(text).Trim();

        // Replace common break tags with newlines, then strip any remaining HTML tags.
        decoded = Regex.Replace(decoded, "<\\s*br\\s*/?>", "\n", RegexOptions.IgnoreCase);
        decoded = Regex.Replace(decoded, "<[^>]+>", string.Empty, RegexOptions.Singleline | RegexOptions.IgnoreCase);

        // Collapse whitespace (including newlines) to single spaces for compact labels.
        var singleLine = Regex.Replace(decoded, "\\s+", " ").Trim();

        return singleLine;
    }
    public static async Task HandleAsync(
        TelegramMessage message,
        string text,
        TelegramApiClient telegram,
        TelegramAttachmentService attachmentService,
        CopilotClient copilotClient,
        ConcurrentDictionary<long, CopilotSession> sessions,
        ConcurrentDictionary<long, PersonalityProfile> personalityProfiles,
        ICollection<AIFunctionDeclaration> assistantTools,
        PersonalityProfile defaultPersonality,
        PersonalityProfile environmentPersonality,
        GmailAssistantService gmailService,
        GoogleCalendarAssistantService calendarService,
        NaturalCommandsAssistantService naturalCommandsService,
        ClipboardAssistantService clipboardService,
        TickerNotificationService tickerNotificationService,
        DadJokeService dadJokeService,
        WebBrowserAssistantService webBrowserService,
        VoiceAdminService voiceAdminService,
        GitHubTodosService gitHubTodosService,
        PodcastSubscriptionsService podcastSubscriptionsService,
        ClipboardHistoryService clipboardHistoryService,
        TextToSpeechService textToSpeechService,
        PronunciationDictionaryService pronunciationService,
        KnownFolderExplorerService knownFolderExplorerService,
        ConcurrentDictionary<long, List<string>> conversationHistories,
        DeveloperTipsService developerTipsService,
        CancellationToken cancellationToken)
    {
        var chatId = message.Chat.Id;
        var profile = GetPersonalityForChat(chatId, personalityProfiles, defaultPersonality);

        var audioCommand = text?.Trim() ?? string.Empty;
        var normalizedAudioCommand = audioCommand.TrimStart('/').Trim();

        if (normalizedAudioCommand.Equals("sound_off", StringComparison.OrdinalIgnoreCase)
            || normalizedAudioCommand.Equals("dnd_on", StringComparison.OrdinalIgnoreCase)
            || normalizedAudioCommand.Equals("do_not_disturb_on", StringComparison.OrdinalIgnoreCase)
            || (!audioCommand.StartsWith('/') && (
                normalizedAudioCommand.Equals("sound off", StringComparison.OrdinalIgnoreCase)
                || normalizedAudioCommand.Equals("dnd on", StringComparison.OrdinalIgnoreCase)
                || normalizedAudioCommand.Equals("do not disturb on", StringComparison.OrdinalIgnoreCase))))
        {
            AssistantAudioSettings.SetMuted(true);
            await telegram.SendMessageInChunksAsync(chatId, "Assistant audio is now muted. Text replies will continue as normal.", cancellationToken);
            return;
        }

        if (normalizedAudioCommand.Equals("sound_on", StringComparison.OrdinalIgnoreCase)
            || normalizedAudioCommand.Equals("dnd_off", StringComparison.OrdinalIgnoreCase)
            || normalizedAudioCommand.Equals("do_not_disturb_off", StringComparison.OrdinalIgnoreCase)
            || (!audioCommand.StartsWith('/') && (
                normalizedAudioCommand.Equals("sound on", StringComparison.OrdinalIgnoreCase)
                || normalizedAudioCommand.Equals("dnd off", StringComparison.OrdinalIgnoreCase)
                || normalizedAudioCommand.Equals("do not disturb off", StringComparison.OrdinalIgnoreCase))))
        {
            AssistantAudioSettings.SetMuted(false);
            await telegram.SendMessageInChunksAsync(chatId, "Assistant audio is now enabled.", cancellationToken);
            return;
        }

        if (normalizedAudioCommand.Equals("sound_status", StringComparison.OrdinalIgnoreCase)
            || normalizedAudioCommand.Equals("dnd_status", StringComparison.OrdinalIgnoreCase)
            || (!audioCommand.StartsWith('/') && (
                normalizedAudioCommand.Equals("sound status", StringComparison.OrdinalIgnoreCase)
                || normalizedAudioCommand.Equals("dnd status", StringComparison.OrdinalIgnoreCase))))
        {
            await telegram.SendMessageInChunksAsync(chatId, AssistantAudioSettings.IsMuted ? "Assistant audio is muted." : "Assistant audio is enabled.", cancellationToken);
            return;
        }

        if (!string.IsNullOrWhiteSpace(text)
            && !text.StartsWith('/')
            && FableRequestMonitorService.IsFableCheckRequest(text))
        {
            try
            {
                var fableService = GetOrCreateFableMonitorService(textToSpeechService, tickerNotificationService);
                var result = await fableService.MonitorOnceAsync(cancellationToken);

                await telegram.SendMessageInChunksAsync(chatId, result.Message, cancellationToken);

                try
                {
                    await textToSpeechService.TrySpeakPreviewAsync(result.Message, cancellationToken, true);
                }
                catch (Exception ttsEx)
                {
                    Console.Error.WriteLine($"[tts.error] Telegram Fable check speak failed: {ttsEx.Message}");
                }

                return;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[fable.telegram] Fable check request failed: {ex.Message}");
                var failureMessage = await BuildFableFailureMessageAsync(ex, cancellationToken);
                await telegram.SendMessageInChunksAsync(
                    chatId,
                    EmojiPalette.Wrap(failureMessage, EmojiPalette.Warning, profile.UseEmoji),
                    cancellationToken);
                return;
            }
        }

        // Wire up the calendar auth notifier so the device-code URL/code is sent back
        // to this chat rather than being written only to the (invisible) process console.
        // Note: this sets a notifier on the singleton calendar service; if multiple
        // chats trigger device-code auth concurrently the last-set notifier will win.
        // That's acceptable for now but may be revisited to route per-operation callbacks.
        calendarService.AuthorizationNotifier = async (_, formattedMessage) =>
        {
            await telegram.SendMessageInChunksAsync(chatId, formattedMessage, cancellationToken);
        };

        // Auto-detect freeform calendar queries (non-slash messages) and short-circuit
        // them to the calendar service to avoid model latency for common requests.
        if (!string.IsNullOrWhiteSpace(text) && !text.StartsWith('/') && LooksLikeCalendarRequest(text))
        {
            try
            {
                if (!calendarService.IsConfigured)
                {
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap(calendarService.GetSetupStatusText(), EmojiPalette.Warning, profile.UseEmoji),
                        cancellationToken);
                    return;
                }

                var events = await calendarService.ListUpcomingEventsAsync(5);
                if (events.Count == 0)
                {
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap("No upcoming events found.", EmojiPalette.Calendar, profile.UseEmoji),
                        cancellationToken);
                    return;
                }

                var eventItems = events.Select(ev => (
                    label: NormalizeEventText(ev.Summary ?? "Event"),
                    secondary: $"Start: {ev.Start?.DateTimeDateTimeOffset}\nEnd: {ev.End?.DateTimeDateTimeOffset}"
                )).ToList();

                var eventList = TelegramRichTextFormatter.LabeledList("📅 Upcoming Events", eventItems);
                await telegram.SendMessageInChunksAsync(chatId, eventList, cancellationToken);
                return;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[calendar.autodetect.error] chat={chatId} {ex.Message}");
                // fall through to normal handling if auto-detect fails
            }
        }

        // If there's a pending proposed todo for this chat, allow quick confirm/edit/cancel commands.
        if (PendingTodoProposals.TryGetValue(chatId, out var pendingProposal))
        {
            var replyText = text?.Trim() ?? string.Empty;
            if (string.Equals(replyText, "confirm", StringComparison.OrdinalIgnoreCase) || string.Equals(replyText, "yes", StringComparison.OrdinalIgnoreCase) || string.Equals(replyText, "create", StringComparison.OrdinalIgnoreCase))
            {
                var result = await gitHubTodosService.AddTodoAsync(pendingProposal.Title, pendingProposal.Body, pendingProposal.Label, cancellationToken);
                PendingTodoProposals.TryRemove(chatId, out _);
                await telegram.SendMessageInChunksAsync(chatId, result, cancellationToken);
                return;
            }

            if (string.Equals(replyText, "cancel", StringComparison.OrdinalIgnoreCase))
            {
                PendingTodoProposals.TryRemove(chatId, out _);
                await telegram.SendMessageInChunksAsync(chatId, "Cancelled the proposed todo.", cancellationToken);
                return;
            }

            if (replyText.StartsWith("edit title", StringComparison.OrdinalIgnoreCase) || replyText.StartsWith("title:", StringComparison.OrdinalIgnoreCase))
            {
                var sep = replyText.IndexOf(':');
                var newTitle = sep >= 0 ? replyText[(sep + 1)..].Trim() : replyText["edit title".Length..].Trim();
                if (string.IsNullOrWhiteSpace(newTitle))
                {
                    await telegram.SendMessageInChunksAsync(chatId, "Please provide a new title after 'edit title:'", cancellationToken);
                    return;
                }

                var updated = pendingProposal with { Title = newTitle };
                PendingTodoProposals[chatId] = updated;
                await telegram.SendMessageInChunksAsync(chatId, $"Updated proposed title to:\n\n{newTitle}\n\nReply 'confirm' to create, 'edit body: <text>' to change the description, or 'cancel'.", cancellationToken);
                return;
            }

            if (replyText.StartsWith("edit body", StringComparison.OrdinalIgnoreCase) || replyText.StartsWith("body:", StringComparison.OrdinalIgnoreCase))
            {
                var sep = replyText.IndexOf(':');
                var newBody = sep >= 0 ? replyText[(sep + 1)..].Trim() : replyText["edit body".Length..].Trim();
                var updated = pendingProposal with { Body = newBody };
                PendingTodoProposals[chatId] = updated;
                await telegram.SendMessageInChunksAsync(chatId, "Updated proposed description. Reply 'confirm' to create or 'edit title: <text>' to change the title.", cancellationToken);
                return;
            }
        }

        // Redact attempts to read or display .env or secrets: replace values with [REDACTED]
        if (!string.IsNullOrWhiteSpace(text) && Regex.IsMatch(text, @"(\.|\b)(env|\.env|env file|show\s+env|show\s+\.env|display\s+env)\b", RegexOptions.IgnoreCase))
        {
            try
            {
                // Look for .env in common locations
                var envPaths = new[]
                {
                    Path.Combine(AppContext.BaseDirectory, ".env"),
                    Path.Combine(Directory.GetCurrentDirectory(), ".env"),
                    ".env"
                };

                string? found = null;
                foreach (var p in envPaths)
                {
                    if (File.Exists(p))
                    {
                        found = p;
                        break;
                    }
                }

                if (found is null)
                {
                    await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap("I will not expose secrets. No .env file was accessible.", EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
                    return;
                }

                var lines = await File.ReadAllLinesAsync(found, cancellationToken);
                var secretKeyPattern = new Regex(@"\b(KEY|TOKEN|SECRET|PASSWORD|CLIENT_SECRET|CLIENT_ID)\b", RegexOptions.IgnoreCase);
                var redactExactKeys = new Regex(@"^(ASSISTANT_MODEL|ANDROID_DEVICE_TOKEN|TELEGRAM_BOT_TOKEN|AZURE_SPEECH_KEY|GMAIL_CLIENT_SECRET_PATH|CALENDAR_CLIENT_SECRET_PATH|NATURAL_COMMANDS_EXECUTABLE|VOICE_LAUNCHER_DB_PATH|VOICE_ADMIN_DB_PATH)\s*=", RegexOptions.IgnoreCase);

                var redacted = lines.Select(l =>
                {
                    if (redactExactKeys.IsMatch(l))
                    {
                        var idx = l.IndexOf('=');
                        if (idx >= 0) return l.Substring(0, idx + 1) + " [REDACTED]";
                    }

                    if (secretKeyPattern.IsMatch(l))
                    {
                        var idx = l.IndexOf('=');
                        if (idx >= 0) return l.Substring(0, idx + 1) + " [REDACTED]";
                    }

                    return l;
                });

                var messageText = "Redacted .env contents:\n" + string.Join("\n", redacted);
                await telegram.SendMessageInChunksAsync(chatId, TelegramRichTextFormatter.CodeBlock(messageText), cancellationToken);
            }
            catch (Exception ex)
            {
                await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap($"I will not expose secrets: {ex.Message}", EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
            }

            return;
        }

        // TTS service isolate route
        if (text.Equals("tts test", StringComparison.OrdinalIgnoreCase) || text.Equals("/tts_test", StringComparison.OrdinalIgnoreCase))
        {
            const string testPhrase = "This is a text to speech service test. If you hear this, Text To Speech is working.";
            await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap("Running TTS test...", EmojiPalette.Rocket, profile.UseEmoji), cancellationToken);

            try
            {
                await textToSpeechService.TrySpeakPreviewAsync(testPhrase, cancellationToken);
                await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap("TTS test completed; check your speaker output.", EmojiPalette.Confirm, profile.UseEmoji), cancellationToken);
            }
            catch (Exception ex)
            {
                await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap($"TTS test failed: {ex.Message}", EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
            }

            return;
        }

        if (TryParsePronunciationAddRequest(text, out var originalWord, out var replacementWord, out var ipa))
        {
            var ssmlPhoneme = BuildSsmlPhoneme(originalWord, ipa);
            var context = ipa is null
                ? "Added from Telegram conversational pronunciation request."
                : $"Added from Telegram conversational pronunciation request. IPA: {ipa}";

            await pronunciationService.AddCorrectionAsync(
                originalWord,
                replacementWord,
                ssmlPhoneme,
                context,
                cancellationToken);

            await telegram.SendMessageInChunksAsync(
                chatId,
                EmojiPalette.Wrap(
                    $"Pronunciation saved: '{originalWord}' -> '{replacementWord}'{(ipa is null ? string.Empty : $" (IPA {ipa})")}. I will use this in future TTS replies.",
                    EmojiPalette.Confirm,
                    profile.UseEmoji),
                cancellationToken);
            return;
        }

        // Voice-friendly natural command syntax (no slash)
        if (text.StartsWith("natural", StringComparison.OrdinalIgnoreCase))
        {
            var commandPayload = text.Length > "natural".Length ? text["natural".Length..].Trim() : string.Empty;

            if (string.IsNullOrWhiteSpace(commandPayload))
            {
                await telegram.SendMessageInChunksAsync(
                    chatId,
                    EmojiPalette.Wrap("Usage: natural <command>", EmojiPalette.Warning, profile.UseEmoji),
                    cancellationToken);
                return;
            }

            var naturalResult = await naturalCommandsService.ExecuteAsync(commandPayload, cancellationToken);
            var naturalContent = EmojiPalette.Wrap(naturalResult.Message, EmojiPalette.Rocket, profile.UseEmoji);
            await SendReplyWithOptionalTelegramAudioAsync(
                chatId,
                naturalContent,
                naturalResult.Message,
                text,
                telegram,
                textToSpeechService,
                cancellationToken,
                "natural command audio failed");

            return;
        }

        if (text.StartsWith("nc", StringComparison.OrdinalIgnoreCase))
        {
            var commandPayload = text.Length > 2 ? text[2..].Trim() : string.Empty;

            if (string.IsNullOrWhiteSpace(commandPayload))
            {
                await telegram.SendMessageInChunksAsync(
                    chatId,
                    EmojiPalette.Wrap("Usage: nc <your question or command>", EmojiPalette.Warning, profile.UseEmoji),
                    cancellationToken);
                return;
            }

            await HandleAssistantVoiceCommandAsync(
                chatId,
                commandPayload,
                telegram,
                copilotClient,
                sessions,
                assistantTools,
                profile,
                knownFolderExplorerService,
                calendarService,
                voiceAdminService,
                textToSpeechService,
                conversationHistories,
                cancellationToken);

            return;
        }

        if (text.StartsWith('/'))
        {
            var command = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0].ToLowerInvariant();
            var commandPayload = string.Empty;
            switch (command)
            {
                case "/start":
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        string.Join("\n\n", new[]
                        {
                            EmojiPalette.Wrap($"Hi! I'm {profile.Name}, your Copilot SDK personal assistant.", EmojiPalette.Wave, profile.UseEmoji),
                            EmojiPalette.Wrap("I can chat, inspect photos and documents you send, and help with Gmail and Google Calendar.", EmojiPalette.Happy, profile.UseEmoji),
                            "Use /help for commands."
                        }),
                        cancellationToken);
                    return;

                case "/help":
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        await BuildHelpTextAsync(profile, cancellationToken),
                        cancellationToken);
                    return;

                case "/authorize":
                case "/refresh_google":
                    {
                        await telegram.SendMessageInChunksAsync(chatId, "Starting Google authorization for Gmail and Calendar. Follow the instructions that appear in your browser or in this chat.", cancellationToken);

                        // Gmail authorization (may open a browser on the host machine)
                        if (gmailService.IsConfigured)
                        {
                            try
                            {
                                await telegram.SendMessageInChunksAsync(chatId, "Starting Gmail interactive auth (a browser may open on the host machine).", cancellationToken);
                                await gmailService.StartInteractiveAuthAsync();
                                await telegram.SendMessageInChunksAsync(chatId, "Gmail authorization completed.", cancellationToken);
                            }
                            catch (Exception ex)
                            {
                                await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap($"Gmail authorization failed: {ex.Message}", EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
                            }
                        }
                        else
                        {
                            await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap(gmailService.GetSetupStatusText(), EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
                        }

                        // Calendar authorization (device-code instructions will be posted in this chat)
                        if (calendarService.IsConfigured)
                        {
                            try
                            {
                                await telegram.SendMessageInChunksAsync(chatId, "Starting Calendar authorization (you will receive a verification URL and code here if device-code flow is used).", cancellationToken);
                                await calendarService.StartInteractiveAuthAsync();
                                await telegram.SendMessageInChunksAsync(chatId, "Calendar authorization completed.", cancellationToken);
                            }
                            catch (Exception ex)
                            {
                                await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap($"Calendar authorization failed: {ex.Message}", EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
                            }
                        }
                        else
                        {
                            await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap(calendarService.GetSetupStatusText(), EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
                        }

                        return;
                    }

                case "/create_event":
                    {
                        if (!calendarService.IsConfigured)
                        {
                            await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap(calendarService.GetSetupStatusText(), EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
                            return;
                        }

                        try
                        {
                            var start = new DateTime(2026, 5, 20, 14, 30, 0, DateTimeKind.Unspecified);
                            var end = start.AddHours(1);
                            var reminders = new List<Google.Apis.Calendar.v3.Data.EventReminder> { new Google.Apis.Calendar.v3.Data.EventReminder { Method = "popup", Minutes = 15 } };
                            var ev = await calendarService.CreateEventAsync("User Interview", "Request type: User Interview\nReminder requested: 15 minutes before the start", start, end, reminders);
                            var link = ev.HtmlLink ?? ev.Id ?? "(no link)";
                            await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap($"Created calendar event: {link}", EmojiPalette.Calendar, profile.UseEmoji), cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap($"Failed to create event: {ex.Message}", EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
                        }

                        return;
                    }

                case "/fable":
                case "/fable_status":
                    {
                        try
                        {
                            var fableService = GetOrCreateFableMonitorService(textToSpeechService, tickerNotificationService);
                            if (!fableService.IsConfigured)
                            {
                                await telegram.SendMessageInChunksAsync(
                                    chatId,
                                    EmojiPalette.Wrap("Fable is not configured. Set FABLE_USERNAME, FABLE_PASSWORD, and FABLE_LOGIN_URL first.", EmojiPalette.Warning, profile.UseEmoji),
                                    cancellationToken);
                                return;
                            }

                            var result = await fableService.MonitorOnceAsync(cancellationToken);
                            var fableMessage = EmojiPalette.Wrap(result.Message, EmojiPalette.Search, profile.UseEmoji);
                            await SendReplyWithOptionalTelegramAudioAsync(
                                chatId,
                                fableMessage,
                                result.Message,
                                text,
                                telegram,
                                textToSpeechService,
                                cancellationToken,
                                "Fable status audio failed");
                        }
                        catch (Exception ex)
                        {
                            var failureMessage = await BuildFableFailureMessageAsync(ex, cancellationToken);
                            await telegram.SendMessageInChunksAsync(
                                chatId,
                                EmojiPalette.Wrap(failureMessage, EmojiPalette.Warning, profile.UseEmoji),
                                cancellationToken);
                        }

                        return;
                    }

                case "/dadjoke":
                    {
                        var searchTerm = ExtractCommandPayload(text);
                        var joke = await dadJokeService.GetJokeAsync(
                            string.IsNullOrWhiteSpace(searchTerm) ? null : searchTerm,
                            cancellationToken);
                        await SendReplyWithOptionalTelegramAudioAsync(
                            chatId,
                            EmojiPalette.Wrap(joke, EmojiPalette.Happy, profile.UseEmoji),
                            joke,
                            text,
                            telegram,
                            textToSpeechService,
                            cancellationToken,
                            "Dad joke speak failed");

                        return;
                    }

                case "/devtips":
                    {
                        var payload = ExtractCommandPayload(text)?.Trim() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(payload))
                        {
                            await telegram.SendMessageInChunksAsync(chatId, "Usage: /devtips on|off|status|now|mode [dotnet|general]|audio [on|off]|schedule <show|hourly|fixed <minutes>|times <hh:mm[,hh:mm]>|random <min> <max>", cancellationToken);
                            return;
                        }

                        var parts = payload.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        var cmd = parts[0].ToLowerInvariant();
                        var arg = parts.Length > 1 ? parts[1].ToLowerInvariant() : string.Empty;

                        switch (cmd)
                        {
                            case "on":
                                var category = string.IsNullOrWhiteSpace(arg) ? "general" : arg;
                                await developerTipsService.EnableForChatAsync(chatId, category, sendAudio: false, cancellationToken: cancellationToken);
                                await telegram.SendMessageInChunksAsync(chatId, $"Developer tips enabled for this chat (category: {category}).", cancellationToken);
                                return;

                            case "off":
                                await developerTipsService.DisableForChatAsync(chatId, cancellationToken);
                                await telegram.SendMessageInChunksAsync(chatId, "Developer tips disabled for this chat.", cancellationToken);
                                return;

                            case "status":
                                var status = developerTipsService.GetStatusForChat(chatId);
                                await telegram.SendMessageInChunksAsync(chatId, status, cancellationToken);
                                return;

                            case "now":
                                await telegram.SendMessageInChunksAsync(chatId, "Forcing an immediate developer tip...", cancellationToken);
                                await developerTipsService.ForceAnnounceForChatAsync(chatId, cancellationToken);
                                return;

                            case "mode":
                                if (string.IsNullOrWhiteSpace(arg) || (arg != "dotnet" && arg != "general"))
                                {
                                    await telegram.SendMessageInChunksAsync(chatId, "Usage: /devtips mode [dotnet|general]", cancellationToken);
                                    return;
                                }

                                await developerTipsService.SetCategoryForChatAsync(chatId, arg, cancellationToken);
                                await telegram.SendMessageInChunksAsync(chatId, $"Developer tips category set to {arg}.", cancellationToken);
                                return;

                            case "audio":
                                if (string.IsNullOrWhiteSpace(arg) || (arg != "on" && arg != "off"))
                                {
                                    await telegram.SendMessageInChunksAsync(chatId, "Usage: /devtips audio [on|off]", cancellationToken);
                                    return;
                                }

                                var sendAudio = arg == "on";
                                await developerTipsService.SetSendAudioForChatAsync(chatId, sendAudio, cancellationToken);
                                await telegram.SendMessageInChunksAsync(chatId, $"Developer tips audio {(sendAudio ? "enabled" : "disabled")} for this chat.", cancellationToken);
                                return;

                            case "schedule":
                                {
                                    if (string.IsNullOrWhiteSpace(arg))
                                    {
                                        await telegram.SendMessageInChunksAsync(chatId, "Usage: /devtips schedule <show|hourly|fixed <minutes>|times <hh:mm[,hh:mm]>|random <min> <max>", cancellationToken);
                                        return;
                                    }

                                    var schedParts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                                    var schedCmd = schedParts[0].ToLowerInvariant();
                                    var schedArg = schedParts.Length > 1 ? schedParts[1] : string.Empty;

                                    switch (schedCmd)
                                    {
                                        case "show":
                                        case "status":
                                            await telegram.SendMessageInChunksAsync(chatId, developerTipsService.GetScheduleDescription(), cancellationToken);
                                            return;

                                        case "hourly":
                                            await developerTipsService.SetScheduleHourlyAsync(cancellationToken: cancellationToken);
                                            await telegram.SendMessageInChunksAsync(chatId, "Schedule set: hourly (top of the hour).", cancellationToken);
                                            return;

                                        case "fixed":
                                            if (!int.TryParse(schedArg, out var mins) || mins <= 0)
                                            {
                                                await telegram.SendMessageInChunksAsync(chatId, "Usage: /devtips schedule fixed <minutes>", cancellationToken);
                                                return;
                                            }

                                            await developerTipsService.SetScheduleFixedAsync(mins, cancellationToken);
                                            await telegram.SendMessageInChunksAsync(chatId, $"Schedule set: every {mins} minute(s).", cancellationToken);
                                            return;

                                        case "times":
                                            {
                                                if (string.IsNullOrWhiteSpace(schedArg))
                                                {
                                                    await telegram.SendMessageInChunksAsync(chatId, "Usage: /devtips schedule times <hh:mm[,hh:mm]>", cancellationToken);
                                                    return;
                                                }

                                                var tokens = schedArg.Replace(',', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                                                var parsed = new List<TimeSpan>();
                                                foreach (var t in tokens)
                                                {
                                                    if (TimeSpan.TryParse(t, out var ts)) parsed.Add(ts);
                                                    else if (TimeSpan.TryParseExact(t, "hh\\:mm", null, out ts)) parsed.Add(ts);
                                                }

                                                if (!parsed.Any())
                                                {
                                                    await telegram.SendMessageInChunksAsync(chatId, "No valid times parsed. Use HH:MM format, e.g. 09:15,18:30", cancellationToken);
                                                    return;
                                                }

                                                await developerTipsService.SetScheduleTimesAsync(parsed, cancellationToken);
                                                await telegram.SendMessageInChunksAsync(chatId, $"Schedule set to times: {string.Join(", ", parsed.Select(p => p.ToString("hh\\:mm"))) }.", cancellationToken);
                                                return;
                                            }

                                        case "random":
                                            {
                                                var rngArg = schedArg.Replace('-', ' ');
                                                var partsR = rngArg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                                                if (partsR.Length < 2 || !int.TryParse(partsR[0], out var minM) || !int.TryParse(partsR[1], out var maxM))
                                                {
                                                    await telegram.SendMessageInChunksAsync(chatId, "Usage: /devtips schedule random <minMinutes> <maxMinutes>", cancellationToken);
                                                    return;
                                                }

                                                await developerTipsService.SetScheduleRandomAsync(minM, maxM, cancellationToken);
                                                await telegram.SendMessageInChunksAsync(chatId, $"Schedule set: random between {minM} and {maxM} minutes.", cancellationToken);
                                                return;
                                            }

                                        default:
                                            await telegram.SendMessageInChunksAsync(chatId, "Unknown schedule command. Use /devtips schedule <show|hourly|fixed|times|random>", cancellationToken);
                                            return;
                                    }
                                }

                            default:
                                await telegram.SendMessageInChunksAsync(chatId, "Unknown /devtips command. Use /devtips on|off|status|now|mode|audio", cancellationToken);
                                return;
                        }
                    }

                case "/gmail_status":
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap(gmailService.GetSetupStatusText(), EmojiPalette.Email, profile.UseEmoji),
                        cancellationToken);
                    return;

                case "/calendar_status":
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap(calendarService.GetSetupStatusText(), EmojiPalette.Calendar, profile.UseEmoji),
                        cancellationToken);
                    return;

                case "/clipboard_status":
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap(clipboardService.GetSetupStatusText(), EmojiPalette.Confirm, profile.UseEmoji),
                        cancellationToken);
                    return;

                case "/calendar_events":
                    if (!calendarService.IsConfigured)
                    {
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap(calendarService.GetSetupStatusText(), EmojiPalette.Warning, profile.UseEmoji),
                            cancellationToken);
                        return;
                    }

                    var events = await calendarService.ListUpcomingEventsAsync(5);
                    if (events.Count == 0)
                    {
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap("No upcoming events found.", EmojiPalette.Calendar, profile.UseEmoji),
                            cancellationToken);
                    }
                    else
                    {
                        var eventItems = events.Select(ev => (
                            label: NormalizeEventText(ev.Summary ?? "Event"),
                            secondary: $"Start: {ev.Start?.DateTimeDateTimeOffset}\nEnd: {ev.End?.DateTimeDateTimeOffset}"
                        )).ToList();
                        var eventList = TelegramRichTextFormatter.LabeledList("📅 Upcoming Events", eventItems);
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            eventList,
                            cancellationToken);
                    }

                    return;

                case "/calendar_create":
                    if (!calendarService.IsConfigured)
                    {
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap(calendarService.GetSetupStatusText(), EmojiPalette.Warning, profile.UseEmoji),
                            cancellationToken);
                        return;
                    }

                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap("To create an event, please use the assistant chat with a command like: 'Create a calendar event titled Meeting tomorrow at 10am for 1 hour.'", EmojiPalette.Calendar, profile.UseEmoji),
                        cancellationToken);
                    return;

                case "/ticker":
                {
                    var payload = ExtractCommandPayload(text);

                    if (string.IsNullOrWhiteSpace(payload))
                    {
                        await tickerNotificationService.FlushAsync();
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap("Ticker notifications flushed to overlay.", EmojiPalette.Confirm, profile.UseEmoji),
                            cancellationToken);
                    }
                    else
                    {
                        if (payload.Contains(":"))
                        {
                            var parts = payload.Split(':', 2);
                            if (Enum.TryParse<TickerCategory>(parts[0], true, out var parsed))
                            {
                                await tickerNotificationService.EnqueueAndFlushAsync(parts[1].Trim(), parsed);
                                await telegram.SendMessageInChunksAsync(
                                    chatId,
                                    EmojiPalette.Wrap($"Enqueued ticker message with category {parsed} and flushed.", EmojiPalette.Confirm, profile.UseEmoji),
                                    cancellationToken);
                                return;
                            }
                        }

                        await tickerNotificationService.EnqueueAndFlushAsync(payload, TickerCategory.Info);
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap("Enqueued ticker message and flushed.", EmojiPalette.Confirm, profile.UseEmoji),
                            cancellationToken);
                    }

                    return;
                }

                case "/weather":
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap("Opening BBC Weather for Maidstone, Kent...", EmojiPalette.Search, profile.UseEmoji),
                        cancellationToken);

                    var weatherUrl = "https://www.bbc.co.uk/weather/ME15";
                    try
                    {
                        _ = Process.Start(new ProcessStartInfo
                        {
                            FileName = weatherUrl,
                            UseShellExecute = true
                        });
                    }
                    catch
                    {
                        // Fall back to NaturalCommands if direct browser launch is unavailable.
                        await naturalCommandsService.ExecuteAsync($"open {weatherUrl}", cancellationToken);
                    }

                    return;

                case "/reset":
                    var removed = sessions.TryRemove(chatId, out var removedSession);
                    if (removed)
                    {
                        await removedSession.DisposeAsync();
                    }

                    Console.WriteLine($"[copilot.session.reset] chat={chatId} removed={removed}");

                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap("Session reset. Start a new conversation anytime.", EmojiPalette.Confirm, profile.UseEmoji),
                        cancellationToken);
                    return;

                case "/personality":
                    await HandlePersonalityCommandAsync(
                        chatId,
                        text,
                        telegram,
                        sessions,
                        personalityProfiles,
                        defaultPersonality,
                        environmentPersonality,
                        cancellationToken);
                    return;

                case "/model":
                    {
                        var configuredModel = SystemPromptBuilder.GetConfiguredModel();
                        try
                        {
                            var session = await GetOrCreateSessionAsync(
                                chatId,
                                telegram,
                                knownFolderExplorerService,
                                copilotClient,
                                sessions,
                                assistantTools,
                                profile,
                                conversationHistories);

                            await ModelSelectionGuard.EnsureSessionUsesConfiguredModelAsync(
                                session,
                                configuredModel,
                                context: $"telegram-model-command-{chatId}",
                                cancellationToken);

                            var active = await session.Rpc.Model.GetCurrentAsync(cancellationToken);
                            var activeModel = string.IsNullOrWhiteSpace(active?.ModelId) ? "(unknown)" : active.ModelId;

                            await telegram.SendMessageInChunksAsync(
                                chatId,
                                $"Configured model: {configuredModel}\nActive model: {activeModel}",
                                cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            await telegram.SendMessageInChunksAsync(
                                chatId,
                                EmojiPalette.Wrap($"Model lock failed: {ex.Message}", EmojiPalette.Warning, profile.UseEmoji),
                                cancellationToken);
                        }

                        return;
                    }

                case "/natural":
                    commandPayload = ExtractCommandPayload(text);

                    if (string.IsNullOrWhiteSpace(commandPayload))
                    {
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap("Usage: /natural <command>", EmojiPalette.Warning, profile.UseEmoji),
                            cancellationToken);
                        return;
                    }

                    var naturalResult = await naturalCommandsService.ExecuteAsync(commandPayload, cancellationToken);
                    var naturalContent = EmojiPalette.Wrap(naturalResult.Message, EmojiPalette.Rocket, profile.UseEmoji);
                    await SendReplyWithOptionalTelegramAudioAsync(
                        chatId,
                        naturalContent,
                        naturalResult.Message,
                        text,
                        telegram,
                        textToSpeechService,
                        cancellationToken,
                        "/natural audio failed");
                    return;

                case "/nc":
                    commandPayload = ExtractCommandPayload(text);

                    if (string.IsNullOrWhiteSpace(commandPayload))
                    {
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap("Usage: /nc <your question or command>", EmojiPalette.Warning, profile.UseEmoji),
                            cancellationToken);
                        return;
                    }

                    await HandleAssistantVoiceCommandAsync(
                        chatId,
                        commandPayload,
                        telegram,
                        copilotClient,
                        sessions,
                        assistantTools,
                        profile,
                        knownFolderExplorerService,
                        calendarService,
                        voiceAdminService,
                        textToSpeechService,
                        conversationHistories,
                        cancellationToken);

                    return;

                case "/podcasts":
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        podcastSubscriptionsService.ListAllSubscriptions(),
                        cancellationToken);
                    return;

                case "/play_podcast":
                    await HandlePlayPodcastCommandAsync(
                        chatId,
                        text,
                        telegram,
                        podcastSubscriptionsService,
                        webBrowserService,
                        profile,
                        cancellationToken);
                    return;

                case "/add_podcast":
                    await HandleAddPodcastCommandAsync(
                        chatId,
                        text,
                        telegram,
                        podcastSubscriptionsService,
                        profile,
                        cancellationToken);
                    return;

                case "/pron_add":
                    commandPayload = ExtractCommandPayload(text);
                    if (!TryParsePronunciationPayload(commandPayload, out var addWord, out var addReplacement, out var addIpa))
                    {
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap("Usage: /pron_add <word> as <replacement> [ipa <ipa>]  (or /pron_add <word>=<replacement> [ipa <ipa>])", EmojiPalette.Warning, profile.UseEmoji),
                            cancellationToken);
                        return;
                    }

                    var addSsmlPhoneme = BuildSsmlPhoneme(addWord, addIpa);
                    var addContext = addIpa is null
                        ? "Added from Telegram /pron_add command."
                        : $"Added from Telegram /pron-add command. IPA: {addIpa}";

                    await pronunciationService.AddCorrectionAsync(
                        addWord,
                        addReplacement,
                        addSsmlPhoneme,
                        addContext,
                        cancellationToken);

                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap($"Saved pronunciation: '{addWord}' -> '{addReplacement}'{(addIpa is null ? string.Empty : $" (IPA {addIpa})") }.", EmojiPalette.Confirm, profile.UseEmoji),
                        cancellationToken);
                    return;

                case "/pron_remove":
                    commandPayload = ExtractCommandPayload(text);
                    if (string.IsNullOrWhiteSpace(commandPayload))
                    {
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap("Usage: /pron_remove <word>", EmojiPalette.Warning, profile.UseEmoji),
                            cancellationToken);
                        return;
                    }

                    await pronunciationService.RemoveCorrectionAsync(commandPayload.Trim(), cancellationToken);
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap($"Removed pronunciation correction for '{commandPayload.Trim()}'.", EmojiPalette.Confirm, profile.UseEmoji),
                        cancellationToken);
                    return;

                case "/pron_list":
                    var pronunciationList = await BuildPronunciationListAsync(pronunciationService, 40);
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        pronunciationList,
                        cancellationToken);
                    return;

                case "/clipboard_search":
                    var keyword = ExtractCommandPayload(text);
                    if (string.IsNullOrWhiteSpace(keyword))
                    {
                        await telegram.SendMessageInChunksAsync(
                            chatId,
                            EmojiPalette.Wrap("Usage: /clipboard_search <keyword>", EmojiPalette.Search, profile.UseEmoji),
                            cancellationToken);
                        return;
                    }

                    var searchResult = await clipboardHistoryService.SearchAsync(keyword, cancellationToken, asHtmlTable: true);
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap(searchResult, EmojiPalette.Search, profile.UseEmoji),
                        cancellationToken);
                    return;

                case "/clipboard_today":
                    var todayResult = await clipboardHistoryService.GetTodayEntriesAsync(cancellationToken, asHtmlTable: true);
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap(todayResult, EmojiPalette.Search, profile.UseEmoji),
                        cancellationToken);
                    return;

                default:
                    await telegram.SendMessageInChunksAsync(
                        chatId,
                        EmojiPalette.Wrap("Unknown command. Use /help to see available commands.", EmojiPalette.Warning, profile.UseEmoji),
                        cancellationToken);
                    return;
            }
        }

    // Handle natural dad joke requests (e.g. "give me a dad joke" or "dad joke about chickens").
    var dadJoke = await TryGetDadJokeAsync(text, dadJokeService, cancellationToken);
    if (!string.IsNullOrWhiteSpace(dadJoke))
    {
        await SendReplyWithOptionalTelegramAudioAsync(
            chatId,
            EmojiPalette.Wrap(dadJoke, EmojiPalette.Happy, profile.UseEmoji),
            dadJoke,
            text,
            telegram,
            textToSpeechService,
            cancellationToken,
            "Dad joke speak failed");

        return;
    }

    TelegramStoredAttachment? storedAttachment = null;

    try
    {
        storedAttachment = await attachmentService.TryStoreMessageAttachmentAsync(message, telegram, cancellationToken);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[telegram.attachment.error] chat={chatId} {ex}");
        await telegram.SendMessageInChunksAsync(
            chatId,
            EmojiPalette.Wrap($"I couldn't download the Telegram attachment: {ex.Message}", EmojiPalette.Warning, profile.UseEmoji),
            cancellationToken);
        return;
    }

    if (string.IsNullOrWhiteSpace(text) && storedAttachment is null)
    {
        return;
    }

        if (storedAttachment is null && await TryHandleNaturalPodcastPlayAsync(
                chatId,
                text,
                telegram,
                podcastSubscriptionsService,
                webBrowserService,
                profile,
                cancellationToken))
        {
            return;
        }

        // Deterministic path for conversational todo add/list requests to avoid model hallucinations.
        if (storedAttachment is null)
        {
            if (LooksLikeTodoAddRequest(text))
            {
                // Try the legacy extraction first, but prefer the voice-aware parser when it produces a concise title/body.
                var legacy = ExtractTodoDataFromText(text);
                var normalized = VoiceInputNormalizer.NormalizeTranscript(text);
                var (proposedTitle, proposedBody) = VoiceIssueParser.ExtractTitleBody(normalized);

                // Decide which parse to use. Prefer the voice parser if it produced a short title and/or a body when legacy did not.
                var useProposed = false;
                if (!string.IsNullOrWhiteSpace(proposedTitle))
                {
                    if (proposedTitle.Length < (legacy.Title?.Length ?? int.MaxValue))
                        useProposed = true;
                    if (string.IsNullOrWhiteSpace(legacy.Description) && !string.IsNullOrWhiteSpace(proposedBody))
                        useProposed = true;
                }

                var titleToUse = useProposed && !string.IsNullOrWhiteSpace(proposedTitle) ? proposedTitle : legacy.Title;
                var descToUse = useProposed ? proposedBody : legacy.Description;
                var projectToUse = legacy.Project;

                if (gitHubTodosService.IsConfigured)
                {
                    if (string.IsNullOrWhiteSpace(titleToUse))
                    {
                        await telegram.SendMessageInChunksAsync(chatId, "Sorry, I couldn't extract a title for the todo. Please rephrase or provide a short title.", cancellationToken);
                        return;
                    }

                    var addResult = await gitHubTodosService.AddTodoAsync(titleToUse, descToUse, projectToUse, cancellationToken);
                    await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap(addResult, EmojiPalette.Confirm, profile.UseEmoji), cancellationToken);
                    return;
                }

                // Voice Admin todos are deprecated; prefer GitHub Personal Todos.
                if (voiceAdminService.IsConfigured && gitHubTodosService.IsConfigured is false)
                {
                    // If only the legacy Voice Admin DB is configured, inform the user it's deprecated and point them to Personal-Todos.
                    await telegram.SendMessageInChunksAsync(chatId,
                        EmojiPalette.Wrap("Voice Admin todos are deprecated. Configure GitHub Personal Todos and use 'add_personal_todo' to create a todo in Personal-Todos.", EmojiPalette.Warning, profile.UseEmoji),
                        cancellationToken);
                    return;
                }

                // If GitHub Personal Todos is not configured, instruct the user how to set it up.
                await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap("No todo backend is configured. Configure GitHub Personal Todos (recommended) by setting GITHUB_PERSONAL_TODOS_TOKEN and GITHUB_TODOS_REPO, then use 'add_personal_todo' to create todos.", EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
                return;
            }

            if (LooksLikeTodoListRequest(text))
            {
                if (gitHubTodosService.IsConfigured)
                {
                    // For GitHub-backed personal todos, list open issues optionally filtered by label.
                    var labelMatch = Regex.Match(text, "\\blabel\\s*(?:=|is|:)?\\s*([\\w\\s-]+)\\b", RegexOptions.IgnoreCase);
                    var label = labelMatch.Success ? labelMatch.Groups[1].Value.Trim() : null;
                    var listResult = await gitHubTodosService.ListOpenIssuesAsync(label, 20, htmlFormat: true, cancellationToken);
                    await telegram.SendMessageInChunksAsync(chatId, listResult, cancellationToken);
                    return;
                }

                if (LooksLikeTodoCsvExportRequest(text))
                {
                    var exportResult = await ExportVoiceAdminTodosToCsvAsync(text, voiceAdminService);
                    await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap(exportResult, EmojiPalette.Confirm, profile.UseEmoji), cancellationToken);
                    return;
                }

                if (voiceAdminService.IsConfigured)
                {
                    var todoTable = await voiceAdminService.ListIncompleteTodosAsync(asHtmlTable: true);
                    await telegram.SendMessageInChunksAsync(chatId, todoTable, cancellationToken);
                    return;
                }

                await telegram.SendMessageInChunksAsync(chatId, EmojiPalette.Wrap("No todo backend is configured. Configure GitHub Personal Todos (recommended).", EmojiPalette.Warning, profile.UseEmoji), cancellationToken);
                return;
            }
        }

        if (LooksLikeModelStatusRequest(text))
        {
            await HandleModelStatusRequestAsync(
                chatId,
                text,
                telegram,
                copilotClient,
                sessions,
                assistantTools,
                profile,
                knownFolderExplorerService,
                conversationHistories,
                cancellationToken);
            return;
        }

        var messageOptions = BuildMessageOptions(text, storedAttachment);
        RecordConversationHistory(chatId, "User", text, conversationHistories);

        try
        {
            var content = await SendWithSessionRecoveryAsync(
                chatId,
                messageOptions,
                telegram,
                knownFolderExplorerService,
                copilotClient,
                sessions,
                assistantTools,
                profile,
                conversationHistories,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(content))
            {
                content = "I could not generate a response. Please try again.";
            }

            content = await ReconcileTodoEmptyClaimAsync(content, voiceAdminService);
            content = StripMisleadingModelClaims(content);
            content = NormalizeConfiguredModelSignoff(content);
            RecordConversationHistory(chatId, "Assistant", content, conversationHistories);

            Console.Error.WriteLine($"[tts.info] Main chat response will be spoken or sent as audio (if enabled).");
            await SendReplyWithOptionalTelegramAudioAsync(
                chatId,
                content,
                content,
                text,
                telegram,
                textToSpeechService,
                cancellationToken,
                "Main chat speak failed");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[copilot.session.error] chat={chatId} {ex}");

            // Only remove the cached session when the error indicates session state is invalid.
            if (ShouldRecycleSessionAfterError(ex) && sessions.TryRemove(chatId, out var failedSession))
            {
                await failedSession.DisposeAsync();
            }

            try
            {
                var reason = ClassifyError(ex);
                await telegram.SendMessageInChunksAsync(
                    chatId,
                    EmojiPalette.Wrap($"I hit an error while generating a reply.\nReason: {reason}\nDetail: {ex.Message}", EmojiPalette.Warning, profile.UseEmoji),
                    cancellationToken);
            }
            catch (Exception sendEx)
            {
                Console.Error.WriteLine($"[telegram.send.error] chat={chatId} {sendEx}");
            }
        }
        finally
        {
            attachmentService.DeleteStoredAttachment(storedAttachment);
        }
    }

    private static async Task<CopilotSession> GetOrCreateSessionAsync(
        long chatId,
        TelegramApiClient telegramClient,
        KnownFolderExplorerService folderService,
        CopilotClient copilotClient,
        ConcurrentDictionary<long, CopilotSession> sessions,
        ICollection<AIFunctionDeclaration> assistantTools,
        PersonalityProfile profile,
        ConcurrentDictionary<long, List<string>> conversationHistories)
    {
        var currentSig = string.Join(";", assistantTools.Select(t => t.Name ?? string.Empty).OrderBy(n => n));

        if (sessions.TryGetValue(chatId, out var existingSession))
        {
            if (SessionToolSignatures.TryGetValue(chatId, out var knownSig) && string.Equals(knownSig, currentSig, StringComparison.Ordinal))
            {
                Console.WriteLine($"[copilot.session.reuse] chat={chatId}");
                return existingSession;
            }

            Console.WriteLine($"[copilot.session.tools_changed] chat={chatId} disposing stale session due to toolset change");
            if (sessions.TryRemove(chatId, out var removed))
            {
                await removed.DisposeAsync();
            }

            SessionToolSignatures.TryRemove(chatId, out _);
        }

        var sendFileTool = AIFunctionFactory.Create(
            async (
                [Description("Folder alias: documents, desktop, downloads, pictures, videos, repo, repos")] string folderAlias,
                [Description("Relative file path inside the selected folder root")] string relativeFilePath) =>
            {
                try
                {
                    if (!folderService.TryResolveFilePath(folderAlias, relativeFilePath, out var resolvedPath))
                    {
                        return $"File not found or path not allowed: {relativeFilePath} (alias {folderAlias}).";
                    }

                    await telegramClient.SendDocumentAsync(chatId, resolvedPath, CancellationToken.None);
                    return $"Sent file '{relativeFilePath}' from '{folderAlias}' to Telegram chat.";
                }
                catch (Exception ex)
                {
                    return $"Failed to send file: {ex.Message}";
                }
            },
            "send_file_to_telegram",
            "Send a file from a known folder to the current Telegram chat. Provide folder alias and relative file path.");

        var sessionTools = assistantTools.Append(sendFileTool.AsDeclarationOnly()).ToList();

        var systemPrompt = SystemPromptBuilder.Build(profile);
        if (conversationHistories.TryGetValue(chatId, out var previousHistory) && previousHistory.Count > 0)
        {
            var snippet = string.Join("\n", previousHistory.TakeLast(12));
            systemPrompt += "\n\n" +
                "[NOTE: previous conversation context preserved for this chat]\n" +
                snippet;
        }

        var configuredModel = SystemPromptBuilder.GetConfiguredModel();
        var createdSession = await copilotClient.CreateSessionAsync(new CreateSessionOptions
        {
            Permissions = new SessionPermissionOptions { OnRequest = PermissionHandler.ApproveAll },
            Model = configuredModel,
            Tools = new SessionToolOptions { Definitions = sessionTools },
            SystemMessage = new SystemMessageConfig
            {
                Content = systemPrompt
            }
        });

        try
        {
            await ModelSelectionGuard.EnsureSessionUsesConfiguredModelAsync(
                createdSession,
                configuredModel,
                context: $"telegram-chat-{chatId}",
                CancellationToken.None);
        }
        catch
        {
            await createdSession.DisposeAsync();
            throw;
        }

        if (sessions.TryAdd(chatId, createdSession))
        {
            SessionToolSignatures[chatId] = currentSig;
            Console.WriteLine($"[copilot.session.create] chat={chatId}");
            return createdSession;
        }

        Console.WriteLine($"[copilot.session.race] chat={chatId} another session already exists; disposing newly created duplicate");
        await createdSession.DisposeAsync();
        return sessions[chatId];
    }

    private static string NormalizeConfiguredModelSignoff(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return content;
        }

        var configuredModel = SystemPromptBuilder.GetConfiguredModel();
        return Regex.Replace(
            content,
            "(?im)^\\s*out(?:\\s+.+)?\\s*$",
            $"Out {configuredModel}");
    }

    private static async Task<string?> SendWithSessionRecoveryAsync(
        long chatId,
        MessageOptions messageOptions,
        TelegramApiClient telegram,
        KnownFolderExplorerService knownFolderExplorerService,
        CopilotClient copilotClient,
        ConcurrentDictionary<long, CopilotSession> sessions,
        ICollection<AIFunctionDeclaration> assistantTools,
        PersonalityProfile profile,
        ConcurrentDictionary<long, List<string>> conversationHistories,
        CancellationToken cancellationToken)
    {
        var session = await GetOrCreateSessionAsync(chatId, telegram, knownFolderExplorerService, copilotClient, sessions, assistantTools, profile, conversationHistories);

        try
        {
            var assistantReply = await session.SendAndWaitAsync(messageOptions, cancellationToken: cancellationToken);
            return assistantReply?.Data.Content?.Trim();
        }
        catch (Exception ex) when (IsSendTimeoutError(ex))
        {
            Console.Error.WriteLine($"[copilot.session.retry] chat={chatId} SendAndWaitAsync timed out; retrying once with a fresh session.");

            await telegram.SendMessageInChunksAsync(
                chatId,
                EmojiPalette.Wrap("I'm busy right now — retrying in a moment...", EmojiPalette.Warning, profile.UseEmoji),
                cancellationToken);

            if (sessions.TryRemove(chatId, out var timedOutSession))
            {
                await timedOutSession.DisposeAsync();
            }

            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);

            var recreatedSession = await GetOrCreateSessionAsync(chatId, telegram, knownFolderExplorerService, copilotClient, sessions, assistantTools, profile, conversationHistories);
            var assistantReply = await recreatedSession.SendAndWaitAsync(messageOptions, cancellationToken: cancellationToken);
            return assistantReply?.Data.Content?.Trim();
        }
        catch (Exception ex) when (IsSessionNotFoundError(ex))
        {
            Console.Error.WriteLine($"[copilot.session.recover] chat={chatId} Session not found; recreating session and retrying once.");

            if (sessions.TryRemove(chatId, out var staleSession))
            {
                await staleSession.DisposeAsync();
            }

            var recreatedSession = await GetOrCreateSessionAsync(chatId, telegram, knownFolderExplorerService, copilotClient, sessions, assistantTools, profile, conversationHistories);
            var assistantReply = await recreatedSession.SendAndWaitAsync(messageOptions, cancellationToken: cancellationToken);
            return assistantReply?.Data.Content?.Trim();
        }
    }

    private static void RecordConversationHistory(long chatId, string role, string text, ConcurrentDictionary<long, List<string>> conversationHistories)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var normalizedText = text.Trim().Replace("\r\n", " ").Replace("\n", " ");
        var entry = $"{role}: {normalizedText}";

        var history = conversationHistories.GetOrAdd(chatId, _ => new List<string>());

        lock (history)
        {
            history.Add(entry);

            if (history.Count > 120)
            {
                history.RemoveRange(0, history.Count - 120);
            }
        }
    }

    private static bool IsSessionNotFoundError(Exception exception)
    {
        var current = exception;
        while (current is not null)
        {
            if (!string.IsNullOrWhiteSpace(current.Message)
                && current.Message.Contains("session not found", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    private static bool IsSendTimeoutError(Exception exception)
    {
        var current = exception;
        while (current is not null)
        {
            if (!string.IsNullOrWhiteSpace(current.Message)
                && current.Message.Contains("SendAndWaitAsync timed out", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    private static bool ShouldRecycleSessionAfterError(Exception exception)
    {
        return IsSessionNotFoundError(exception) || IsSendTimeoutError(exception);
    }

    private static string ClassifyError(Exception exception)
    {
        if (IsSendTimeoutError(exception))
            return "The AI model took too long to respond (>1 min). This usually means Copilot is under heavy load. Try again in a moment.";

        if (IsSessionNotFoundError(exception))
            return "The AI session expired or was lost. A fresh session has been created — try sending your message again.";

        if (exception is OperationCanceledException or TaskCanceledException)
            return "The request was cancelled, likely because it was taking too long. Try again.";

        if (exception.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("429", StringComparison.Ordinal))
            return "Rate limit hit — too many requests in a short period. Wait a few seconds and try again.";

        if (exception.Message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("401", StringComparison.Ordinal))
            return "Authentication failed. The Copilot token may have expired — a restart may be needed.";

        if (exception.Message.Contains("network", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("connection", StringComparison.OrdinalIgnoreCase)
            || exception is System.Net.Http.HttpRequestException)
            return "Network or connection error communicating with Copilot. Check internet connectivity.";

        return $"Unexpected error ({exception.GetType().Name}). Check the server logs for the full stack trace.";
    }

    private static async Task HandleAssistantVoiceCommandAsync(
        long chatId,
        string commandPayload,
        TelegramApiClient telegram,
        CopilotClient copilotClient,
        ConcurrentDictionary<long, CopilotSession> sessions,
        ICollection<AIFunctionDeclaration> assistantTools,
        PersonalityProfile profile,
        KnownFolderExplorerService knownFolderExplorerService,
        GoogleCalendarAssistantService calendarService,
        VoiceAdminService voiceAdminService,
        TextToSpeechService textToSpeechService,
        ConcurrentDictionary<long, List<string>> conversationHistories,
        CancellationToken cancellationToken)
    {
        var messageOptions = new MessageOptions { Prompt = commandPayload };

        RecordConversationHistory(chatId, "User", commandPayload, conversationHistories);

        // Fast-path: simple calendar/listing requests should be handled locally to avoid
        // Copilot/model latency. This returns a quick calendar summary without waiting
        // for the model when a calendar intent is detected.
        try
        {
            if (LooksLikeCalendarRequest(commandPayload))
            {
                if (!calendarService.IsConfigured)
                {
                    var msg = "Google Calendar integration is not configured. Use /calendar-status for setup instructions.";
                    await SendReplyWithOptionalTelegramAudioAsync(
                        chatId,
                        EmojiPalette.Wrap(msg, EmojiPalette.Warning, profile.UseEmoji),
                        msg,
                        commandPayload,
                        telegram,
                        textToSpeechService,
                        cancellationToken,
                        $"[calendar.fastpath.notconfigured] chat={chatId}");
                    return;
                }

                var events = await calendarService.ListUpcomingEventsAsync(5);
                if (events.Count == 0)
                {
                    var noMsg = "No upcoming events found.";
                    await SendReplyWithOptionalTelegramAudioAsync(
                        chatId,
                        EmojiPalette.Wrap(noMsg, EmojiPalette.Calendar, profile.UseEmoji),
                        noMsg,
                        commandPayload,
                        telegram,
                        textToSpeechService,
                        cancellationToken,
                        $"[calendar.fastpath.none] chat={chatId}");
                    return;
                }

                var eventItems = events.Select(ev => (
                    label: NormalizeEventText(ev.Summary ?? "Event"),
                    secondary: $"Start: {ev.Start?.DateTimeDateTimeOffset}\nEnd: {ev.End?.DateTimeDateTimeOffset}"
                )).ToList();

                var eventList = TelegramRichTextFormatter.LabeledList("📅 Upcoming Events", eventItems);
                var speech = string.Join(", ", events.Select(ev => $"{NormalizeEventText(ev.Summary ?? "Event")} at {ev.Start?.DateTimeDateTimeOffset}"));

                await SendReplyWithOptionalTelegramAudioAsync(
                    chatId,
                    eventList,
                    speech,
                    commandPayload,
                    telegram,
                    textToSpeechService,
                    cancellationToken,
                    $"[calendar.fastpath.success] chat={chatId}");

                RecordConversationHistory(chatId, "Assistant", eventList, conversationHistories);
                return;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[calendar.fastpath.error] chat={chatId} {ex.Message}");
            // Fall through to AI fallback if local handling fails.
        }

        var content = await SendWithSessionRecoveryAsync(
            chatId,
            messageOptions,
            telegram,
            knownFolderExplorerService,
            copilotClient,
            sessions,
            assistantTools,
            profile,
            conversationHistories,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(content))
        {
            content = "I could not generate a response. Please try again.";
        }

        content = await ReconcileTodoEmptyClaimAsync(content, voiceAdminService);
        content = StripMisleadingModelClaims(content);
        content = NormalizeConfiguredModelSignoff(content);
        RecordConversationHistory(chatId, "Assistant", content, conversationHistories);

        await SendReplyWithOptionalTelegramAudioAsync(
            chatId,
            content,
            content,
            commandPayload,
            telegram,
            textToSpeechService,
            cancellationToken,
            $"[tts.speak.error] chat={chatId}");
    }

    private static bool LooksLikeTodoListRequest(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var mentionsTodo = Regex.IsMatch(text, "\\b(todos?|to\\s*do|task|tasks|pending|open items?)\\b", RegexOptions.IgnoreCase);

        // Avoid matching non-list sentences in conversational content, e.g. "what they are" or "add a todo".
        var mentionsAdd = Regex.IsMatch(text, "\\b(add|create|remind|note|new)\\b", RegexOptions.IgnoreCase);
        if (mentionsAdd && mentionsTodo)
            return false;

        var asksToList = Regex.IsMatch(text,
            "\\b(" +
            "todo list|list (todos?|tasks?)|show (todos?|tasks?)|check (todos?|tasks?)|" +
            "open (todos?|tasks?)|what.*(left|pending|open|todos?|tasks?)|still (todos?|tasks?)" +
            ")\\b",
            RegexOptions.IgnoreCase);

        return mentionsTodo && asksToList;
    }

    private static bool LooksLikeCalendarRequest(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var mentionsCalendar = Regex.IsMatch(text, "\\b(calendar|calendars|events?|appointments?|meetings|schedule)\\b", RegexOptions.IgnoreCase);
        if (!mentionsCalendar)
            return false;

        // Avoid routing create/update/delete calendar actions down the list/show fast-path.
        var mentionsCreateOrUpdate = Regex.IsMatch(
            text,
            "\\b(add|create|book|schedule|set up|plan|move|reschedule|update|edit|change|cancel|delete|remove)\\b",
            RegexOptions.IgnoreCase);
        if (mentionsCreateOrUpdate)
            return false;

        var asksToList = Regex.IsMatch(
            text,
            "\\b(" +
            "list|show|display|" +
            "what(?:'s| is)\\s+(?:on\\s+)?(?:(?:my\\s+)?)?(?:calendar|schedule)|" +
            "what\\s+do\\s+i\\s+have|" +
            "do\\s+i\\s+have\\s+anything|" +
            "upcoming|" +
            "today(?:'s)?\\s+(?:calendar|schedule|events?|appointments?|meetings)|" +
            "tomorrow(?:'s)?\\s+(?:calendar|schedule|events?|appointments?|meetings)|" +
            "this\\s+week(?:'s)?\\s+(?:calendar|schedule|events?|appointments?|meetings)|" +
            "next\\s+week(?:'s)?\\s+(?:calendar|schedule|events?|appointments?|meetings)" +
            ")\\b",
            RegexOptions.IgnoreCase);

        return asksToList;
    }

    private static bool LooksLikeModelStatusRequest(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return Regex.IsMatch(
            text,
            "\\b(current|actual|active|using|used|running)\\b.{0,40}\\b(model|model id)\\b|\\bwhat model\\b|\\b/model\\b",
            RegexOptions.IgnoreCase);
    }

    private static async Task HandleModelStatusRequestAsync(
        long chatId,
        string userText,
        TelegramApiClient telegram,
        CopilotClient copilotClient,
        ConcurrentDictionary<long, CopilotSession> sessions,
        ICollection<AIFunctionDeclaration> assistantTools,
        PersonalityProfile profile,
        KnownFolderExplorerService knownFolderExplorerService,
        ConcurrentDictionary<long, List<string>> conversationHistories,
        CancellationToken cancellationToken)
    {
        var configuredModel = SystemPromptBuilder.GetConfiguredModel();

        try
        {
            var session = await GetOrCreateSessionAsync(
                chatId,
                telegram,
                knownFolderExplorerService,
                copilotClient,
                sessions,
                assistantTools,
                profile,
                conversationHistories);

            await ModelSelectionGuard.EnsureSessionUsesConfiguredModelAsync(
                session,
                configuredModel,
                context: $"telegram-model-status-{chatId}",
                cancellationToken);

            var active = await session.Rpc.Model.GetCurrentAsync(cancellationToken);
            var activeModel = string.IsNullOrWhiteSpace(active?.ModelId) ? "(unknown)" : active.ModelId;

            RecordConversationHistory(chatId, "User", userText, conversationHistories);
            var statusReply = $"Configured model: {configuredModel}\nActive model: {activeModel}\nOut {configuredModel}";
            RecordConversationHistory(chatId, "Assistant", statusReply, conversationHistories);

            await telegram.SendMessageInChunksAsync(chatId, statusReply, cancellationToken);
        }
        catch (Exception ex)
        {
            await telegram.SendMessageInChunksAsync(
                chatId,
                EmojiPalette.Wrap($"Model lock/status check failed: {ex.Message}", EmojiPalette.Warning, profile.UseEmoji),
                cancellationToken);
        }
    }

    private static string StripMisleadingModelClaims(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return content;
        }

        var sanitized = Regex.Replace(
            content,
            "(?im)^.*\\b(powered by|underlying model|model id)\\b.*(?:\\r?\\n)?",
            string.Empty);

        return sanitized.Trim();
    }

    private static bool LooksLikeNoTodoClaim(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return false;

        return Regex.IsMatch(content, "\\b(no|none|empty)\\b", RegexOptions.IgnoreCase)
            && Regex.IsMatch(content, "\\b(todos?|to\\s*do|task|tasks)\\b", RegexOptions.IgnoreCase);
    }

    private static bool LooksLikeTodoAddRequest(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var mentionsTodo = Regex.IsMatch(text, "\\b(todos?|to\\s*do|task|tasks?)\\b", RegexOptions.IgnoreCase);
        var mentionsAdd = Regex.IsMatch(text, "\\b(add|create|remind|note|new)\\b", RegexOptions.IgnoreCase);
        return mentionsTodo && mentionsAdd;
    }

    private static TodoData ExtractTodoDataFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new TodoData("New todo", null, null, 0);

        string? title = null;
        string? description = null;
        string? project = null;
        int priority = 0;

        // Look for structured format: "title of X and description of Y"
        var lowerText = text.ToLowerInvariant();

        // Extract title: "title of [X] and/description/priority"
        var titleOfIndex = lowerText.IndexOf("title of ", StringComparison.OrdinalIgnoreCase);
        if (titleOfIndex >= 0)
        {
            titleOfIndex += "title of ".Length;
            // Find where title ends: look for " and ", " description ", " priority ", or end
            int titleEndIndex = FindNextDelimiter(lowerText, titleOfIndex, new[] { " and ", " description of ", " priority ", " project " });
            if (titleEndIndex > titleOfIndex)
            {
                title = text.Substring(titleOfIndex, titleEndIndex - titleOfIndex).Trim();
            }
        }

        // Extract description: "description of [X] and/priority/project"
        var descriptionOfIndex = lowerText.IndexOf("description of ", StringComparison.OrdinalIgnoreCase);
        if (descriptionOfIndex >= 0)
        {
            descriptionOfIndex += "description of ".Length;
            // Find where description ends: look for " and ", " priority ", " project ", " make it a priority"
            int descEndIndex = FindNextDelimiter(lowerText, descriptionOfIndex, new[] { " and ", " priority ", " project ", " make it ", " make a priority " });
            if (descEndIndex > descriptionOfIndex)
            {
                description = text.Substring(descriptionOfIndex, descEndIndex - descriptionOfIndex).Trim();
            }
        }

        // Extract priority: look for "priority of X" or "make it a priority of X"
        var priorityMatch = Regex.Match(text, @"(?:priority\s+of|make\s+(?:it\s+)?a?\s+priority\s+of)\s+([0-9]+|zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety)", RegexOptions.IgnoreCase);
        if (priorityMatch.Success)
        {
            var priorityStr = priorityMatch.Groups[1].Value;
            if (int.TryParse(priorityStr, out int p))
            {
                priority = p;
            }
            else
            {
                priority = TextNumberToInt(priorityStr);
            }
        }

        // Extract project: "project of X" or "project is X"
        var projectMatch = Regex.Match(text, @"\bproject\s+(?:of|is)\s+([^\s]+(?:\s+[^\s]+){0,3})(?:\s+and|\s+priority|\s+description|\s|$)", RegexOptions.IgnoreCase);
        if (projectMatch.Success && !string.IsNullOrWhiteSpace(projectMatch.Groups[1].Value))
        {
            project = projectMatch.Groups[1].Value.Trim();
        }

        // If no explicit title was found, try the old extraction method
        if (string.IsNullOrWhiteSpace(title))
        {
            title = ExtractTodoTitleFromText(text);
        }

        // Heuristic: if we ended up using the full message as the title (or the title is very long),
        // prefer to store the full message as the description and generate a concise title instead.
        var sanitizedFull = text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(description))
        {
            var usedFullAsTitle = string.Equals(title?.Trim(), sanitizedFull, StringComparison.Ordinal);
            if (usedFullAsTitle || (title?.Length ?? 0) > 120)
            {
                description = sanitizedFull;

                // Local helper to produce a short, readable title from a longer sentence.
                static string ShortTitleFrom(string s, int maxLen = 60)
                {
                    if (string.IsNullOrWhiteSpace(s)) return "New todo";
                    s = s.Trim();
                    // Try first sentence
                    var firstPunct = s.IndexOfAny(new[] { '.', '!', '?' });
                    if (firstPunct > 0)
                        s = s.Substring(0, firstPunct).Trim();

                    // If still long, prefer text before common clause words
                    var clauseDelims = new[] { " to ", " for ", " so that ", " because ", "," };
                    foreach (var d in clauseDelims)
                    {
                        var idx = s.IndexOf(d, StringComparison.OrdinalIgnoreCase);
                        if (idx > 0)
                        {
                            s = s.Substring(0, idx).Trim();
                            break;
                        }
                    }

                    if (s.Length > maxLen)
                        s = s.Substring(0, maxLen).Trim();

                    // Remove trailing non-word punctuation
                    s = Regex.Replace(s, @"[\u2000-\u206F\p{P}\p{S}]+$", string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(s)) return "New todo";
                    return s;
                }

                title = ShortTitleFrom(sanitizedFull, 60);
            }
        }

        // Ensure title length is reasonable (keep titles short for GitHub Issues list readability)
        if (!string.IsNullOrWhiteSpace(title) && title.Length > 60)
            title = title.Substring(0, 60).Trim() + "...";

        // Ensure description length is reasonable
        if (!string.IsNullOrWhiteSpace(description) && description.Length > 500)
            description = description.Substring(0, 500).Trim() + "...";

        return new TodoData(title ?? "New todo", description, project, priority);
    }

    private static int FindNextDelimiter(string text, int startIndex, string[] delimiters)
    {
        int closestIndex = text.Length;
        foreach (var delimiter in delimiters)
        {
            var index = text.IndexOf(delimiter, startIndex, StringComparison.OrdinalIgnoreCase);
            if (index >= 0 && index < closestIndex)
            {
                closestIndex = index;
            }
        }
        return closestIndex;
    }

    private static int TextNumberToInt(string text)
    {
        var lowerText = text.Trim().ToLowerInvariant();
        return lowerText switch
        {
            "zero" => 0,
            "one" => 1,
            "two" => 2,
            "three" => 3,
            "four" => 4,
            "five" => 5,
            "six" => 6,
            "seven" => 7,
            "eight" => 8,
            "nine" => 9,
            "ten" => 10,
            "eleven" => 11,
            "twelve" => 12,
            "thirteen" => 13,
            "fourteen" => 14,
            "fifteen" => 15,
            "sixteen" => 16,
            "seventeen" => 17,
            "eighteen" => 18,
            "nineteen" => 19,
            "twenty" => 20,
            "thirty" => 30,
            "forty" => 40,
            "fifty" => 50,
            "sixty" => 60,
            "seventy" => 70,
            "eighty" => 80,
            "ninety" => 90,
            _ => 0
        };
    }

    private class TodoData
    {
        public string Title { get; }
        public string? Description { get; }
        public string? Project { get; }
        public int Priority { get; }

        public TodoData(string title, string? description, string? project, int priority)
        {
            Title = title;
            Description = description;
            Project = project;
            Priority = priority;
        }
    }

    private static string ExtractTodoTitleFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "New todo";

        var match = Regex.Match(text,
            "\\b(?:remind me to|add (?:a )?new (?:todo|task)|add (?:todo|task)|create (?:todo|task))\\s+(.+?)($|\\.|\\?|!|\\bas that\\b|\\bso that\\b|\\bbecause\\b|\\bplease\\b)",
            RegexOptions.IgnoreCase);

        if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
        {
            var title = match.Groups[1].Value.Trim();
            if (title.Length > 180)
                title = title.Substring(0, 180).Trim() + "...";
            return title;
        }

        var sanitized = text.Trim();
        if (sanitized.Length > 180)
            sanitized = sanitized.Substring(0, 180).Trim() + "...";

        return sanitized;
    }

    private static bool LooksLikeTodoCsvExportRequest(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var exportWords = "\\b(csv|comma[- ]?separated|spreadsheet|excel|export|download|save to file)\\b";
        return LooksLikeTodoListRequest(text) && Regex.IsMatch(text, exportWords, RegexOptions.IgnoreCase);
    }

    private static async Task<string> ExportVoiceAdminTodosToCsvAsync(string text, VoiceAdminService voiceAdminService)
    {
        var projectOrCategoryMatch = Regex.Match(text, "\\b(project|category)\\s*(?:=|is|:)?\\s*([\\w\\s-]+)\\b", RegexOptions.IgnoreCase);
        var projectOrCategory = projectOrCategoryMatch.Success ? projectOrCategoryMatch.Groups[2].Value.Trim() : null;

        var maxResultMatch = Regex.Match(text, "\\b(top|first|latest)\\s+(\\d{1,3})\\b", RegexOptions.IgnoreCase);
        var maxResults = maxResultMatch.Success ? int.Parse(maxResultMatch.Groups[2].Value) : (int?)null;

        var rowsResult = await voiceAdminService.GetIncompleteTodosRowsAsync(projectOrCategory, maxResults);
        if (!rowsResult.Success)
            return rowsResult.Message;

        if (!rowsResult.Rows.Any())
            return "No incomplete Voice Admin todo items found.";

        var repoRoot = Path.GetFullPath(EnvironmentSettings.ReadString("ASSISTANT_REPO_DIRECTORY", Directory.GetCurrentDirectory()));
        var exportFolder = Path.Combine(repoRoot, "db_exports");
        Directory.CreateDirectory(exportFolder);

        var outputFileName = SanitizeFileName($"voice_admin_todos_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv");
        var fullPath = Path.Combine(exportFolder, outputFileName);

        try
        {
            File.WriteAllText(fullPath, BuildCsvContent(rowsResult.Rows), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex)
        {
            return $"Failed to write CSV file '{fullPath}': {ex.Message}";
        }

        try
        {
            var codeProcess = new ProcessStartInfo
            {
                FileName = "code",
                Arguments = $"\"{fullPath}\"",
                UseShellExecute = true,
                WorkingDirectory = exportFolder
            };

            Process.Start(codeProcess);
            return $"Voice Admin CSV exported to {fullPath}. Opened in Visual Studio Code.";
        }
        catch (Exception ex)
        {
            return $"Voice Admin CSV exported to {fullPath}. Could not open in VS Code automatically: {ex.Message}";
        }
    }

    private static string BuildCsvContent(IEnumerable<IDictionary<string, object?>> rows)
    {
        var first = rows.FirstOrDefault();
        if (first == null)
            return string.Empty;

        var columns = first.Keys.ToArray();
        var sb = new StringBuilder();

        sb.AppendLine(string.Join(",", columns.Select(EscapeCsvValue)));

        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(",", columns.Select(col => EscapeCsvValue(row.ContainsKey(col) ? row[col] : null))));
        }

        return sb.ToString();
    }

    private static string EscapeCsvValue(object? value)
    {
        if (value == null)
            return string.Empty;

        var asString = value.ToString() ?? string.Empty;
        var needsQuotes = asString.Contains(',') || asString.Contains('"') || asString.Contains('\n') || asString.Contains('\r');
        var escaped = asString.Replace("\"", "\"\"");
        return needsQuotes ? $"\"{escaped}\"" : escaped;
    }

    private static string SanitizeFileName(string fileName)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(c.ToString(), "_");
        }

        return fileName;
    }

    private static async Task<string> ReconcileTodoEmptyClaimAsync(string content, VoiceAdminService voiceAdminService)
    {
        if (!voiceAdminService.IsConfigured || !LooksLikeNoTodoClaim(content))
            return content;

        var verified = await voiceAdminService.ListIncompleteTodosAsync(asHtmlTable: true);
        var isActuallyEmpty = verified.StartsWith("No incomplete Voice Admin todo items found.", StringComparison.OrdinalIgnoreCase)
            || verified.StartsWith("No incomplete Voice Admin todo items found for project/category matching", StringComparison.OrdinalIgnoreCase);

        return isActuallyEmpty ? content : verified;
    }

    private static bool IsAudioReplyRequested(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        return Regex.IsMatch(text,
            @"\b(reply|respond|send|give|answer)\b.{0,20}\b(?:as|in|with)\b.{0,10}\b(audio|voice|speech|wav|wave(?:\s+file)?|spoken)\b" +
            @"|\b(reply|respond|send|give|answer)\b.{0,20}\b(audio|voice|speech|wav|wave(?:\s+file)?|spoken)\b.{0,10}\b(reply|response|message)\b" +
            @"|\b(audio|voice|speech|wav|wave(?:\s+file)?|spoken)\b.{0,20}\b(reply|response|message)\b" +
            @"|\b(read|say)\b.{0,20}\b(out\s*loud|as\s+(audio|voice|speech|wav|wave(?:\s+file)?))\b",
            RegexOptions.IgnoreCase);
    }

    private static bool IsTextRepresentationOfAudioRequested(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var mentionsAudioSource = Regex.IsMatch(text,
            @"\b(audio|voice|speech|wav|wave|recording|recorded|voice\s+note|sound\s+file)\b",
            RegexOptions.IgnoreCase);

        if (!mentionsAudioSource)
            return false;

        return Regex.IsMatch(text,
            @"\b(transcrib(?:e|ed|ing)|transcript|text\s+representation|text\s+version|written\s+version|write\s+(?:it|that|this)?\s*out|as\s+text|in\s+text|into\s+text|to\s+text)\b",
            RegexOptions.IgnoreCase);
    }

    private static bool ShouldSendTelegramAudio(string? userRequestText)
    {
        if (IsTextRepresentationOfAudioRequested(userRequestText ?? string.Empty))
        {
            return false;
        }

        var userWantsAudio = userRequestText is not null && IsAudioReplyRequested(userRequestText);
        // Only send synthesized WAV files when the user explicitly requests audio.
        // Previously this also sent audio when Telegram wasn't focused; that behavior is disabled.
        return userWantsAudio;
    }

    private static async Task SendReplyWithOptionalTelegramAudioAsync(
        long chatId,
        string telegramText,
        string speechText,
        string? userRequestText,
        TelegramApiClient telegram,
        TextToSpeechService textToSpeechService,
        CancellationToken cancellationToken,
        string ttsErrorContext)
    {
        // Detect structured todo proposals returned by guarded functions and present a confirmation flow.
        if (TryExtractTodoProposalFromText(telegramText, out var proposal))
        {
            PendingTodoProposals[chatId] = proposal!;
            var reply = $"I parsed your message into a proposed todo:\n\nTitle: {proposal!.Title}\n\nDescription: {proposal.Body}\n\nReply 'confirm' to create it, 'edit title: <text>' or 'edit body: <text>' to modify, or 'cancel'.";
            await telegram.SendMessageInChunksAsync(chatId, reply, cancellationToken);
            return;
        }

        if (IsTextRepresentationOfAudioRequested(userRequestText ?? string.Empty))
        {
            await telegram.SendMessageInChunksAsync(chatId, telegramText, cancellationToken);
            return;
        }

        var sendTelegramAudio = ShouldSendTelegramAudio(userRequestText);

        if (!sendTelegramAudio)
        {
            await telegram.SendMessageInChunksAsync(chatId, telegramText, cancellationToken);
        }

        try
        {
            await SpeakOrSendAudioAsync(chatId, speechText, textToSpeechService, telegram, cancellationToken, userRequestText);
        }
        catch (Exception ttsEx)
        {
            Console.Error.WriteLine($"[tts.error] {ttsErrorContext}: {ttsEx.Message}");

            // Audio-only mode should still deliver a response if synthesis/upload fails.
            if (sendTelegramAudio)
            {
                await telegram.SendMessageInChunksAsync(chatId, telegramText, cancellationToken);
            }
        }
    }

    private static bool TryExtractTodoProposalFromText(string text, out ProposedTodo? proposal)
    {
        proposal = null;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        int start = text.IndexOf('{');
        while (start >= 0)
        {
            int end = text.IndexOf('}', start);
            while (end >= 0)
            {
                var candidate = text.Substring(start, end - start + 1);
                try
                {
                    using var doc = JsonDocument.Parse(candidate);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("requiresConfirmation", out var req) && req.ValueKind == JsonValueKind.True)
                    {
                        var proposedTitle = root.TryGetProperty("proposedTitle", out var pt) ? pt.GetString() ?? string.Empty : string.Empty;
                        var proposedBody = root.TryGetProperty("proposedBody", out var pb) ? pb.GetString() : null;
                        var label = root.TryGetProperty("label", out var pl) ? pl.GetString() : null;
                        proposal = new ProposedTodo(proposedTitle, proposedBody, label);
                        return true;
                    }
                }
                catch
                {
                    // ignore parse errors and try next candidate
                }

                end = text.IndexOf('}', end + 1);
            }

            start = text.IndexOf('{', start + 1);
        }

        return false;
    }

    private static bool IsTelegramDesktopFocused()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            var foregroundWindow = NativeMethods.GetForegroundWindow();
            if (foregroundWindow == IntPtr.Zero)
                return false;

            NativeMethods.GetWindowThreadProcessId(foregroundWindow, out var foregroundPid);
            if (foregroundPid == 0)
                return false;

            var telegramProcesses = Process.GetProcessesByName("Telegram");
            return telegramProcesses.Any(p => (uint)p.Id == foregroundPid);
        }
        catch
        {
            return false;
        }
    }

    // Speaks the text locally when possible (user at the PC).
    // By default, do not send synthesized WAV files; only send audio when the user
    // explicitly requests an audio reply in their message.
    private static async Task SpeakOrSendAudioAsync(
        long chatId,
        string text,
        TextToSpeechService textToSpeechService,
        TelegramApiClient telegram,
        CancellationToken cancellationToken,
        string? userRequestText = null)
    {
        if (!ShouldSendTelegramAudio(userRequestText))
        {
            await textToSpeechService.TrySpeakPreviewAsync(text, cancellationToken);
        }
        else
        {
            // Force synthesis: user explicitly requested audio.
            var tmpFile = await textToSpeechService.SynthesizePreviewToWavFileAsync(text, cancellationToken, force: true);
            if (!string.IsNullOrWhiteSpace(tmpFile))
            {
                try
                {
                    await telegram.SendDocumentAsync(chatId, tmpFile, cancellationToken);
                }
                finally
                {
                    try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                }
            }
        }
    }

    private static string ExtractCommandPayload(string text)
    {
        var parts = text.Split(' ', 2, StringSplitOptions.TrimEntries);
        return parts.Length < 2 ? string.Empty : parts[1];
    }

    private static async Task<string?> TryGetDadJokeAsync(string text, DadJokeService dadJokeService, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Only trigger on explicit dad joke requests.
        if (!Regex.IsMatch(text, "\\bdad\\s*joke\\b", RegexOptions.IgnoreCase))
        {
            return null;
        }

        // Attempt to find an optional search term (e.g. "dad joke about chickens").
        var match = Regex.Match(text, "\\bdad\\s*joke(?:\\s*(?:about|on|of)\\s+(.+))?$", RegexOptions.IgnoreCase);
        var term = match.Success && match.Groups.Count > 1 ? match.Groups[1].Value.Trim() : string.Empty;

        // Ensure we don't pass empty term to the API.
        return await dadJokeService.GetJokeAsync(string.IsNullOrWhiteSpace(term) ? null : term, cancellationToken);
    }

    private static PersonalityProfile GetPersonalityForChat(
        long chatId,
        ConcurrentDictionary<long, PersonalityProfile> personalityProfiles,
        PersonalityProfile defaultPersonality)
    {
        return personalityProfiles.TryGetValue(chatId, out var profile)
            ? profile
            : defaultPersonality;
    }

    private static MessageOptions BuildMessageOptions(string text, TelegramStoredAttachment? storedAttachment)
    {
        var prompt = BuildPrompt(text, storedAttachment);
        var options = new MessageOptions
        {
            Prompt = prompt
        };

        if (storedAttachment is null)
        {
            return options;
        }

        options.Attachments = new List<Attachment>
        {
            new AttachmentFile
            {
                Type = "file",
                Path = storedAttachment.LocalPath,
                DisplayName = storedAttachment.DisplayName
            }
        };

        return options;
    }

    private static string BuildPrompt(string text, TelegramStoredAttachment? storedAttachment)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        if (storedAttachment is null)
        {
            return "Please help the user.";
        }

        return $"The user sent a Telegram {storedAttachment.Kind} attachment named '{storedAttachment.DisplayName}' with no caption. Inspect the attachment, describe the relevant contents briefly, and ask a concise follow-up if their intent is unclear.";
    }

    private static async Task<string> BuildHelpTextAsync(PersonalityProfile profile, CancellationToken cancellationToken)
    {
            var commandRows = new[]
        {
            FormatCommandLine("/start", "welcome message", EmojiPalette.Wave, profile.UseEmoji),
            FormatCommandLine("/help", "show commands", EmojiPalette.Commands, profile.UseEmoji),
            FormatCommandLine("/sound_off", "mute assistant speech (text replies continue)", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/sound_on", "enable assistant speech", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/sound_status", "check whether assistant speech is muted", EmojiPalette.Commands, profile.UseEmoji),
            FormatCommandLine("/dnd_on", "turn Do Not Disturb on (mute assistant speech)", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/dnd_off", "turn Do Not Disturb off", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/dnd_status", "check Do Not Disturb status", EmojiPalette.Commands, profile.UseEmoji),
            FormatCommandLine("/do_not_disturb_on", "turn Do Not Disturb on", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/do_not_disturb_off", "turn Do Not Disturb off", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/reset", "reset your Copilot session", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/gmail_status", "check Gmail setup", EmojiPalette.Email, profile.UseEmoji),
            FormatCommandLine("/calendar_status", "check Google Calendar setup", EmojiPalette.Calendar, profile.UseEmoji),
            FormatCommandLine("/clipboard_status", "check clipboard setup", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/clipboard_search <keyword>", "search clipboard history", EmojiPalette.Search, profile.UseEmoji),
            FormatCommandLine("/clipboard_today", "view today's clipboard history", EmojiPalette.Search, profile.UseEmoji),
            FormatCommandLine("/calendar_events", "list upcoming Google Calendar events", EmojiPalette.Calendar, profile.UseEmoji),
            FormatCommandLine("/calendar_create", "create a new Google Calendar event", EmojiPalette.Calendar, profile.UseEmoji),
            FormatCommandLine("/authorize", "start Google auth for Gmail & Calendar", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/create_event", "create the scheduled test event (20 May 2026 14:30 BST)", EmojiPalette.Calendar, profile.UseEmoji),
            FormatCommandLine("/fable", "check current Fable request availability", EmojiPalette.Search, profile.UseEmoji),
            FormatCommandLine("/podcasts", "list subscribed podcasts", EmojiPalette.Music, profile.UseEmoji),
            FormatCommandLine("/play_podcast <name> [N]", "play Nth latest episode (default 1)", EmojiPalette.Music, profile.UseEmoji),
            FormatCommandLine("/add_podcast <name> <search>", "add podcast subscription", EmojiPalette.Music, profile.UseEmoji),
            FormatCommandLine("/devtips on|off|status|now|mode|audio|schedule", "developer tips controls", EmojiPalette.Rocket, profile.UseEmoji),
            FormatCommandLine("/pron_add <word> as <replacement> [ipa <ipa>]", "add pronunciation correction for TTS", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/pron_remove <word>", "remove pronunciation correction", EmojiPalette.Confirm, profile.UseEmoji),
            FormatCommandLine("/pron_list", "list pronunciation corrections", EmojiPalette.Commands, profile.UseEmoji),
            FormatCommandLine("/weather", "open BBC Weather for Maidstone, Kent", EmojiPalette.Search, profile.UseEmoji),
            FormatCommandLine("/dadjoke [keyword]", "get a random dad joke (optional keyword)", EmojiPalette.Happy, profile.UseEmoji),
            FormatCommandLine("/natural <command>", "run a NaturalCommands command locally", EmojiPalette.Rocket, profile.UseEmoji),
            FormatCommandLine("/nc <command>", "short alias for /natural", EmojiPalette.Rocket, profile.UseEmoji),
            FormatCommandLine("/personality ...", "adjust tone and emoji settings", EmojiPalette.Personality, profile.UseEmoji)
        };

        var supportedSlashCommands = commandRows
            .Select(row => Regex.Match(row, @"/[a-z][a-z0-9_]*", RegexOptions.IgnoreCase).Value)
            .Where(command => !string.IsNullOrWhiteSpace(command))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var voiceCommandAliases = await VoiceAdminSearchService.FromEnvironment()
            .ListTelegramSlashCommandVoiceCommandsForHelpAsync(supportedSlashCommands, cancellationToken);

        // Put each spoken phrase directly beside the slash command it invokes.
        var aliasesBySlashCommand = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(
            voiceCommandAliases,
            @"•\s*(?<spoken>.*?)\s+→\s*(?<slash>/[a-z][a-z0-9_]*)",
            RegexOptions.IgnoreCase))
        {
            var spokenCommand = match.Groups["spoken"].Value.Trim();
            var slashCommand = match.Groups["slash"].Value.Trim();
            if (string.IsNullOrWhiteSpace(spokenCommand))
                continue;

            if (!aliasesBySlashCommand.TryGetValue(slashCommand, out var aliases))
            {
                aliases = new List<string>();
                aliasesBySlashCommand[slashCommand] = aliases;
            }

            if (!aliases.Contains(spokenCommand, StringComparer.OrdinalIgnoreCase))
                aliases.Add(spokenCommand);
        }

        // Keep the help output aligned with apps/telegram.talon. The Voice Admin
        // database may not yet have imported newly added Talon commands, so merge
        // the known Telegram mappings here with any aliases discovered in the database.
        var talonAliasesBySlashCommand = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["/start"] = ["start session"],
            ["/help"] = ["list commands", "would help", "word help"],
            ["/reset"] = ["reset session"],
            ["/sound_off"] = ["mute assistant"],
            ["/sound_on"] = ["unmute assistant"],
            ["/sound_status"] = ["assistant sound status"],
            ["/dnd_on"] = ["do not disturb on"],
            ["/dnd_off"] = ["do not disturb off"],
            ["/dnd_status"] = ["do not disturb status"],
            ["/do_not_disturb_on"] = ["do not disturb enable"],
            ["/do_not_disturb_off"] = ["do not disturb disable"],
            ["/gmail_status"] = ["check gmail status"],
            ["/calendar_status"] = ["check calendar status"],
            ["/clipboard_status"] = ["check clipboard status"],
            ["/clipboard_search"] = ["search clipboard"],
            ["/clipboard_today"] = ["view clipboard today"],
            ["/calendar_events"] = ["list calendar events"],
            ["/calendar_create"] = ["create calendar event"],
            ["/authorize"] = ["authorize google"],
            ["/create_event"] = ["create scheduled test event"],
            ["/fable"] = ["check fable availability"],
            ["/podcasts"] = ["list podcasts"],
            ["/play_podcast"] = ["play podcast"],
            ["/add_podcast"] = ["add podcast"],
            ["/devtips"] = ["developer tips"],
            ["/natural"] = ["natural command"],
            ["/nc"] = ["natural commands"],
            ["/tts_test"] = ["test text to speech"]
        };

        foreach (var (slashCommand, spokenCommands) in talonAliasesBySlashCommand)
        {
            if (!aliasesBySlashCommand.TryGetValue(slashCommand, out var aliases))
            {
                aliases = new List<string>();
                aliasesBySlashCommand[slashCommand] = aliases;
            }

            foreach (var spokenCommand in spokenCommands)
            {
                if (!aliases.Contains(spokenCommand, StringComparer.OrdinalIgnoreCase))
                    aliases.Add(spokenCommand);
            }
        }

        commandRows = commandRows
            .Select(row =>
            {
                var slashCommand = Regex.Match(row, @"/[a-z][a-z0-9_]*", RegexOptions.IgnoreCase).Value;
                return aliasesBySlashCommand.TryGetValue(slashCommand, out var aliases)
                    ? $"{row}  🎤 {string.Join(", ", aliases)}"
                    : row;
            })
            .ToArray();

        var personalityStatus = GetPersonalityStatusText(profile);
        var commandHeader = EmojiPalette.Wrap("Commands:", EmojiPalette.Commands, profile.UseEmoji);

        return string.Join("\n", new[]
        {
            EmojiPalette.Wrap(personalityStatus, EmojiPalette.Personality, profile.UseEmoji),
            string.Empty,
            commandHeader,
            string.Join("\n", commandRows),
            string.Empty,
            "You can also send a Telegram photo or document directly. It will be forwarded to Copilot as an attachment.",
            string.Empty,
            "Personality quick controls:",
            "/personality emoji on|off|subtle|moderate|expressive",
            "/personality tone friendly|professional|witty|calm|irreverent",
            "/personality reset"
        }.Where(line => !string.IsNullOrWhiteSpace(line)));
    }

    private static bool TryParsePronunciationPayload(string payload, out string originalWord, out string replacementWord, out string? ipa)
    {
        originalWord = string.Empty;
        replacementWord = string.Empty;
        ipa = null;

        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var normalized = payload.Trim();

        var ipaMatch = Regex.Match(
            normalized,
            "\\s+(?:ipa|phoneme)\\s*[=:]?\\s*(?<ipa>.+)$",
            RegexOptions.IgnoreCase);

        if (ipaMatch.Success)
        {
            ipa = NormalizeIpaToken(ipaMatch.Groups["ipa"].Value);
            normalized = normalized[..ipaMatch.Index].Trim();
            if (string.IsNullOrWhiteSpace(ipa))
            {
                ipa = null;
            }
        }

        var equalsParts = normalized.Split('=', 2, StringSplitOptions.TrimEntries);
        if (equalsParts.Length == 2)
        {
            originalWord = NormalizePronunciationToken(equalsParts[0]);
            replacementWord = NormalizePronunciationToken(equalsParts[1]);
            return !string.IsNullOrWhiteSpace(originalWord) && !string.IsNullOrWhiteSpace(replacementWord);
        }

        var asMatch = Regex.Match(
            normalized,
            "^(?<word>.+?)\\s+(?:as|to|like)\\s+(?<replacement>.+)$",
            RegexOptions.IgnoreCase);

        if (!asMatch.Success)
            return false;

        originalWord = NormalizePronunciationToken(asMatch.Groups["word"].Value);
        replacementWord = NormalizePronunciationToken(asMatch.Groups["replacement"].Value);
        return !string.IsNullOrWhiteSpace(originalWord) && !string.IsNullOrWhiteSpace(replacementWord);
    }

    private static bool TryParsePronunciationAddRequest(string text, out string originalWord, out string replacementWord, out string? ipa)
    {
        originalWord = string.Empty;
        replacementWord = string.Empty;
        ipa = null;

        if (string.IsNullOrWhiteSpace(text))
            return false;

        var normalized = text.Trim();

        var directAddMatch = Regex.Match(
            normalized,
            "^(?:please\\s+)?(?:add|set|save|create)\\s+(?:a\\s+)?pronunciation(?:\\s+for)?\\s+(?<payload>.+)$",
            RegexOptions.IgnoreCase);

        if (directAddMatch.Success)
        {
            return TryParsePronunciationPayload(directAddMatch.Groups["payload"].Value, out originalWord, out replacementWord, out ipa);
        }

        var pronounceMatch = Regex.Match(
            normalized,
            "^(?:please\\s+)?(?:pronounce|say)\\s+(?<payload>.+)$",
            RegexOptions.IgnoreCase);

        if (pronounceMatch.Success)
        {
            return TryParsePronunciationPayload(pronounceMatch.Groups["payload"].Value, out originalWord, out replacementWord, out ipa);
        }

        return false;
    }

    private static string? BuildSsmlPhoneme(string originalWord, string? ipa)
    {
        if (string.IsNullOrWhiteSpace(originalWord) || string.IsNullOrWhiteSpace(ipa))
            return null;

        var safeWord = EscapeXml(originalWord.Trim());
        var safeIpa = EscapeXmlAttribute(ipa.Trim());
        return $"<phoneme alphabet='ipa' ph='{safeIpa}'>{safeWord}</phoneme>";
    }

    private static string NormalizeIpaToken(string value)
    {
        var token = value
            .Trim()
            .Trim('"')
            .Trim('\'')
            .Trim();

        if (token.Length >= 2 && token.StartsWith('/') && token.EndsWith('/'))
        {
            token = token[1..^1].Trim();
        }

        return token;
    }

    private static string EscapeXml(string input)
    {
        return input
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);
    }

    private static string EscapeXmlAttribute(string input)
    {
        return EscapeXml(input);
    }

    private static string? TryExtractIpaFromSsml(string? ssmlPhoneme)
    {
        if (string.IsNullOrWhiteSpace(ssmlPhoneme))
            return null;

        var match = Regex.Match(ssmlPhoneme, "ph=['\"](?<ipa>[^'\"]+)['\"]", RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;

        return match.Groups["ipa"].Value.Trim();
    }

    private static string NormalizePronunciationToken(string value)
    {
        return value
            .Trim()
            .Trim('"')
            .Trim('\'')
            .Trim();
    }

    private static async Task<string> BuildPronunciationListAsync(PronunciationDictionaryService pronunciationService, int maxItems)
    {
        var lines = new List<string>();
        await foreach (var entry in pronunciationService.ListAllAsync())
        {
            var ipa = TryExtractIpaFromSsml(entry.SsmlPhoneme);
            var ipaSuffix = string.IsNullOrWhiteSpace(ipa) ? string.Empty : $" (IPA {ipa})";
            lines.Add($"- {entry.OriginalWord} -> {entry.Replacement}{ipaSuffix}");
            if (lines.Count >= maxItems)
            {
                break;
            }
        }

        if (lines.Count == 0)
        {
            return "No pronunciation corrections are configured.";
        }

        return "Pronunciation corrections:\n" + string.Join("\n", lines);
    }

    private static async Task HandlePersonalityCommandAsync(
        long chatId,
        string text,
        TelegramApiClient telegram,
        ConcurrentDictionary<long, CopilotSession> sessions,
        ConcurrentDictionary<long, PersonalityProfile> personalityProfiles,
        PersonalityProfile defaultPersonality,
        PersonalityProfile environmentPersonality,
        CancellationToken cancellationToken)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var current = GetPersonalityForChat(chatId, personalityProfiles, defaultPersonality);

        if (parts.Length < 2)
        {
            await telegram.SendMessageInChunksAsync(
                chatId,
                BuildPersonalityUsageText(current),
                cancellationToken);
            return;
        }

        var section = parts[1].ToLowerInvariant();
        PersonalityProfile updated;
        string confirmation;

        switch (section)
        {
            case "reset":
                updated = environmentPersonality;
                personalityProfiles[chatId] = updated;
                confirmation = "Personality reset to environment defaults.";
                break;

            case "emoji":
                if (parts.Length < 3)
                {
                    await telegram.SendMessageInChunksAsync(chatId, BuildPersonalityUsageText(current), cancellationToken);
                    return;
                }

                var emojiSetting = parts[2].ToLowerInvariant();
                switch (emojiSetting)
                {
                    case "on":
                        updated = current with { UseEmoji = true };
                        confirmation = "Emoji enabled.";
                        break;
                    case "off":
                        updated = current with { UseEmoji = false };
                        confirmation = "Emoji disabled.";
                        break;
                    case "subtle":
                        updated = current with { UseEmoji = true, EmojiDensity = EmojiDensity.Subtle };
                        confirmation = "Emoji density set to Subtle.";
                        break;
                    case "moderate":
                        updated = current with { UseEmoji = true, EmojiDensity = EmojiDensity.Moderate };
                        confirmation = "Emoji density set to Moderate.";
                        break;
                    case "expressive":
                        updated = current with { UseEmoji = true, EmojiDensity = EmojiDensity.Expressive };
                        confirmation = "Emoji density set to Expressive.";
                        break;
                    default:
                        await telegram.SendMessageInChunksAsync(chatId, BuildPersonalityUsageText(current), cancellationToken);
                        return;
                }

                personalityProfiles[chatId] = updated;
                break;

            case "tone":
                if (parts.Length < 3 || !Enum.TryParse<AssistantTone>(parts[2], ignoreCase: true, out var tone))
                {
                    await telegram.SendMessageInChunksAsync(chatId, BuildPersonalityUsageText(current), cancellationToken);
                    return;
                }

                updated = current with { Tone = tone };
                personalityProfiles[chatId] = updated;
                confirmation = $"Tone set to {tone}.";
                break;

            default:
                await telegram.SendMessageInChunksAsync(chatId, BuildPersonalityUsageText(current), cancellationToken);
                return;
        }

        if (sessions.TryRemove(chatId, out var removedSession))
        {
            await removedSession.DisposeAsync();
        }

        await telegram.SendMessageInChunksAsync(
            chatId,
            string.Join("\n", new[]
            {
                EmojiPalette.Wrap(confirmation, EmojiPalette.Confirm, updated.UseEmoji),
                EmojiPalette.Wrap(GetPersonalityStatusText(updated), EmojiPalette.Personality, updated.UseEmoji)
            }),
            cancellationToken);
    }

    private static string BuildPersonalityUsageText(PersonalityProfile profile)
    {
        return string.Join("\n", new[]
        {
            EmojiPalette.Wrap("Usage:", EmojiPalette.Personality, profile.UseEmoji),
            "/personality emoji on",
            "/personality emoji off",
            "/personality emoji subtle",
            "/personality emoji expressive",
            "/personality tone witty",
            "/personality reset"
        });
    }

    private static string GetPersonalityStatusText(PersonalityProfile profile)
    {
        var emojiState = profile.UseEmoji ? profile.EmojiDensity.ToString() : "Off";
        return $"Personality: {profile.Name} | Tone: {profile.Tone} | Emoji: {emojiState}";
    }

    private static async Task HandlePlayPodcastCommandAsync(
        long chatId,
        string text,
        TelegramApiClient telegram,
        PodcastSubscriptionsService podcastSubscriptionsService,
        WebBrowserAssistantService webBrowserService,
        PersonalityProfile profile,
        CancellationToken cancellationToken)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length < 2)
        {
            await telegram.SendMessageInChunksAsync(
                chatId,
                EmojiPalette.Wrap("Usage: /play_podcast <podcast-name> [episode-number]", EmojiPalette.Music, profile.UseEmoji),
                cancellationToken);
            return;
        }

        // Reconstruct podcast name from all parts except the command and optional episode number
        var episodeNumber = 1;
        var lastPart = parts[^1];
        var podcastNameParts = new List<string>();

        // Check if the last part is a number (episode)
        if (int.TryParse(lastPart, out var parsedEpisode))
        {
            episodeNumber = parsedEpisode;
            // All parts except first (command) and last (episode number) form the podcast name
            podcastNameParts.AddRange(parts.Skip(1).SkipLast(1));
        }
        else
        {
            // All parts except first (command) form the podcast name
            podcastNameParts.AddRange(parts.Skip(1));
        }

        var podcastName = string.Join(" ", podcastNameParts);

        if (string.IsNullOrWhiteSpace(podcastName))
        {
            await telegram.SendMessageInChunksAsync(
                chatId,
                EmojiPalette.Wrap("Please provide a podcast name.", EmojiPalette.Music, profile.UseEmoji),
                cancellationToken);
            return;
        }

        await telegram.SendMessageInChunksAsync(
            chatId,
            EmojiPalette.Wrap($"🎵 Playing {podcastName} episode {episodeNumber}...", EmojiPalette.Music, profile.UseEmoji),
            cancellationToken);

        var playbackResult = await PlayPodcastEpisodeAsync(
            podcastName,
            episodeNumber,
            podcastSubscriptionsService,
            webBrowserService);

        await telegram.SendMessageInChunksAsync(
            chatId,
            EmojiPalette.Wrap(playbackResult, EmojiPalette.Music, profile.UseEmoji),
            cancellationToken);
    }

    private static async Task HandleAddPodcastCommandAsync(
        long chatId,
        string text,
        TelegramApiClient telegram,
        PodcastSubscriptionsService podcastSubscriptionsService,
        PersonalityProfile profile,
        CancellationToken cancellationToken)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length < 3)
        {
            await telegram.SendMessageInChunksAsync(
                chatId,
                EmojiPalette.Wrap("Usage: /add_podcast <podcast-name> <search-term>", EmojiPalette.Music, profile.UseEmoji),
                cancellationToken);
            return;
        }

        var podcastName = parts[1];
        var searchTerm = string.Join(' ', parts.Skip(2));

        await podcastSubscriptionsService.AddSubscriptionAsync(podcastName, searchTerm);

        await telegram.SendMessageInChunksAsync(
            chatId,
            EmojiPalette.Wrap($"✅ Added podcast '{podcastName}' with search term '{searchTerm}'", EmojiPalette.Confirm, profile.UseEmoji),
            cancellationToken);
    }

    private static async Task<string> PlayPodcastEpisodeAsync(
        string podcastName,
        int episodeNumber,
        PodcastSubscriptionsService podcastSubscriptionsService,
        WebBrowserAssistantService webBrowserService)
    {
        if (episodeNumber < 1 || episodeNumber > 100)
        {
            return "Episode number must be between 1 and 100.";
        }

        var subscription = podcastSubscriptionsService.ResolveSubscription(podcastName);
        if (subscription == null)
        {
            var availableList = podcastSubscriptionsService.ListAllSubscriptions();
            return $"Podcast '{podcastName}' not found.\n\n{availableList}";
        }

        if (!string.IsNullOrWhiteSpace(subscription.DirectUrl))
        {
            if (episodeNumber == 1 && IsLikelyYouTubeChannelUrl(subscription.DirectUrl))
            {
                return await webBrowserService.PlayLatestFromYouTubeChannelAsync(subscription.DirectUrl);
            }

            return await webBrowserService.OpenInDefaultBrowserAsync(subscription.DirectUrl);
        }

        var searchQuery = episodeNumber == 1
            ? $"{subscription.Name} {subscription.SearchTerm}"
            : $"{subscription.Name} {subscription.SearchTerm} episode {episodeNumber}";

        return await webBrowserService.PlayTopYouTubeResultAsync(searchQuery, podcastMode: true);
    }

    private static bool IsLikelyYouTubeChannelUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!uri.Host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = uri.AbsolutePath ?? string.Empty;
        return path.StartsWith("/@", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/channel/", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/c/", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatCommandLine(string command, string description, string emoji, bool useEmoji)
    {
        return $"{EmojiPrefix(emoji, useEmoji)}{command} - {description}";
    }

    private static async Task<bool> TryHandleNaturalPodcastPlayAsync(
        long chatId,
        string text,
        TelegramApiClient telegram,
        PodcastSubscriptionsService podcastSubscriptionsService,
        WebBrowserAssistantService webBrowserService,
        PersonalityProfile profile,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var lower = text.ToLowerInvariant();
        if (!lower.Contains("play", StringComparison.Ordinal) ||
            !lower.Contains("podcast", StringComparison.Ordinal))
        {
            return false;
        }

        var requestedEpisode = 1;
        var episodeMatch = Regex.Match(text, @"\bepisode\s+(\d{1,3})\b", RegexOptions.IgnoreCase);
        if (episodeMatch.Success && int.TryParse(episodeMatch.Groups[1].Value, out var parsedEpisode))
        {
            requestedEpisode = parsedEpisode;
        }

        var subscription = podcastSubscriptionsService.ResolveSubscription(text);
        if (subscription is null)
        {
            return false;
        }

        await telegram.SendMessageInChunksAsync(
            chatId,
            EmojiPalette.Wrap($"🎵 Playing {subscription.Name} episode {requestedEpisode}...", EmojiPalette.Music, profile.UseEmoji),
            cancellationToken);

        var playbackResult = await PlayPodcastEpisodeAsync(
            subscription.Name,
            requestedEpisode,
            podcastSubscriptionsService,
            webBrowserService);

        await telegram.SendMessageInChunksAsync(
            chatId,
            EmojiPalette.Wrap(playbackResult, EmojiPalette.Music, profile.UseEmoji),
            cancellationToken);

        return true;
    }

    private static string EmojiPrefix(string emoji, bool useEmoji)
    {
        return useEmoji ? $"{emoji} " : "- ";
    }
}

internal static class NativeMethods
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}

