using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

internal static class AssistantToolsFactory
{
    public static List<AIFunctionDeclaration> Build(
        GmailAssistantService gmailService,
        GoogleCalendarAssistantService calendarService,
        NaturalCommandsAssistantService naturalCommandsService,
        ClipboardAssistantService clipboardService,
        TickerNotificationService tickerNotificationService,
        DadJokeService dadJokeService,
        WebBrowserAssistantService webBrowserService,
        VoiceAdminService voiceAdminService,
        VoiceAdminSearchService voiceAdminSearchService,
        WindowsFocusAssistService windowsFocusAssistService,
        GenericDatabaseService genericDatabaseService,
        TalonUserDirectoryService talonUserDirectoryService,
        KnownFolderExplorerService knownFolderExplorerService,
        PodcastSubscriptionsService podcastSubscriptionsService,
        ClipboardHistoryService clipboardHistoryService,
        GitHubTodosService gitHubTodosService,
        ComputerToolsService computerToolsService,
        DesktopAutomationService desktopAutomationService,
        WindowsUiAutomationService windowsUiAutomationService,
        ScreenAnnotationService screenAnnotationService)
    {
        var tools = new List<AIFunction>
        {
            AIFunctionFactory.Create(
                () => screenAnnotationService.GetStatusAsync(),
                "screen_annotation_status",
                "Check the availability of Bob's click-through desktop annotation overlay."),
            AIFunctionFactory.Create(
                async (
                    [Description("Top-left screen X coordinate in physical pixels. Prefer bounds from the inspected Windows UI Automation element.")] int x,
                    [Description("Top-left screen Y coordinate in physical pixels. Prefer bounds from the inspected Windows UI Automation element.")] int y,
                    [Description("Width of the highlighted region in pixels.")] int width,
                    [Description("Height of the highlighted region in pixels.")] int height,
                    [Description("Colour: Red, Orange, Yellow, Green, Blue, Cyan, Magenta, or White.")] string color = "Red",
                    [Description("Seconds to display; 0 keeps the annotation until cleared.")] int durationSeconds = 0) =>
                    await screenAnnotationService.HighlightRegionAsync(x, y, width, height, color, durationSeconds),
                "highlight_screen_region",
                "Draw a visible rectangle around a screen region without moving the mouse or taking focus. For application controls, inspect/search the target with Windows UI Automation first and use the control's reported screen bounds; do not guess coordinates."),
            AIFunctionFactory.Create(
                async (
                    [Description("Arrow start screen X coordinate in physical pixels.")] int startX,
                    [Description("Arrow start screen Y coordinate in physical pixels.")] int startY,
                    [Description("Arrow tip screen X coordinate in physical pixels.")] int endX,
                    [Description("Arrow tip screen Y coordinate in physical pixels.")] int endY,
                    [Description("Colour: Red, Orange, Yellow, Green, Blue, Cyan, Magenta, or White.")] string color = "Red",
                    [Description("Seconds to display; 0 keeps the annotation until cleared.")] int durationSeconds = 0) =>
                    await screenAnnotationService.DrawArrowAsync(startX, startY, endX, endY, color, durationSeconds),
                "draw_screen_arrow",
                "Draw a click-through arrow between two physical screen coordinates. Use known UI Automation bounds or coordinates supplied by the user; do not guess."),
            AIFunctionFactory.Create(
                async (
                    [Description("Label top-left screen X coordinate in physical pixels.")] int x,
                    [Description("Label top-left screen Y coordinate in physical pixels.")] int y,
                    [Description("Short label text, maximum 160 characters.")] string text,
                    [Description("Colour: Red, Orange, Yellow, Green, Blue, Cyan, Magenta, or White.")] string color = "Yellow",
                    [Description("Seconds to display; 0 keeps the annotation until cleared.")] int durationSeconds = 0) =>
                    await screenAnnotationService.AddLabelAsync(x, y, text, color, durationSeconds),
                "add_screen_label",
                "Place a short text label at a physical screen coordinate without intercepting clicks. Use known UI Automation bounds or coordinates supplied by the user; do not guess."),
            AIFunctionFactory.Create(
                async () => await screenAnnotationService.ClearAsync(),
                "clear_screen_annotations",
                "Remove all current screen annotations."),
            AIFunctionFactory.Create(
                () => windowsUiAutomationService.GetSetupStatusText(),
                "windows_ui_automation_status",
                "Check whether the Windows App CLI is installed and available for generic Windows UI Automation."),
            AIFunctionFactory.Create(
                async (
                    [Description("Application process name or visible window title, for example notepad, msedge, devenv, or Calculator")] string application,
                    [Description("Maximum UI tree depth to inspect (1-8, default 4)")] int depth = 4) =>
                    await windowsUiAutomationService.InspectApplicationAsync(application, depth),
                "inspect_windows_application",
                "Read-only: inspect the accessible UI tree of any running Windows application. Use this before choosing controls to interact with."),
            AIFunctionFactory.Create(
                async (
                    [Description("Application process name or visible window title")] string application,
                    [Description("Text, AutomationId, or selector returned by inspect_windows_application")] string selector,
                    [Description("Optional UI control type such as Button, Edit, Text, ComboBox, or MenuItem")] string? controlType = null) =>
                    await windowsUiAutomationService.SearchElementsAsync(application, selector, controlType),
                "search_windows_ui",
                "Read-only: find matching accessible controls in a Windows application. Prefer selectors returned by inspect_windows_application."),
            AIFunctionFactory.Create(
                async (
                    [Description("Application process name or visible window title")] string application,
                    [Description("Exact selector returned by inspect_windows_application or search_windows_ui")] string selector) =>
                    await windowsUiAutomationService.GetElementValueAsync(application, selector),
                "get_windows_ui_value",
                "Read the current value of a UI element without changing the application."),
            AIFunctionFactory.Create(
                async (
                    [Description("Application process name or visible window title")] string application,
                    [Description("Exact selector returned by inspect_windows_application or search_windows_ui")] string selector,
                    [Description("New value to enter into the selected control")] string value) =>
                    await windowsUiAutomationService.SetElementValueAsync(application, selector, value),
                "set_windows_ui_value",
                "Set the value of an accessible control. Only do this when the user has asked for the change; verify the result with get_windows_ui_value."),
            AIFunctionFactory.Create(
                async (
                    [Description("Application process name or visible window title")] string application,
                    [Description("Exact selector returned by inspect_windows_application or search_windows_ui")] string selector) =>
                    await windowsUiAutomationService.InvokeElementAsync(application, selector),
                "invoke_windows_ui_element",
                "Invoke an accessible control such as a button or menu item. Use only after inspecting the target. Ask the user before actions that submit, send, delete, purchase, or otherwise have significant consequences."),
            AIFunctionFactory.Create(
                ([Description("Optional email address that should own Gmail access")] string? expectedAccount = null) =>
                    gmailService.GetSetupStatus(expectedAccount),
                "gmail_setup_status",
                "Check whether Gmail integration is configured and return setup instructions when it is not."),
            AIFunctionFactory.Create(
                async (
                    [Description("Maximum number of inbox emails to return (1-20)")] int maxResults = 5,
                    [Description("Optional Gmail query filter (for example: from:amazon newer_than:7d)")] string? query = null,
                    [Description("When true (default), only return unread emails. Set to false to search all emails regardless of read status.")] bool unreadOnly = true) =>
                    await gmailService.ListUnreadMessagesAsync(maxResults, query, unreadOnly),
                "list_unread_gmail",
                "List inbox messages from Gmail with subject, sender, date, and snippet. By default returns only unread messages; set unreadOnly=false to search all messages including already-read ones."),
            AIFunctionFactory.Create(
                async ([Description("Gmail message id returned by list_unread_gmail")] string messageId) =>
                    await gmailService.ReadMessageAsync(messageId),
                "read_gmail_message",
                "Read details and body preview of a Gmail message by its message id."),
            AIFunctionFactory.Create(
                ([Description("Optional email address that should own Calendar access")] string? expectedAccount = null) =>
                    calendarService.GetSetupStatusText(),
                "calendar_setup_status",
                "Check whether Google Calendar integration is configured and return setup instructions when it is not."),
            AIFunctionFactory.Create(
                async ([Description("Maximum number of upcoming events to return (1-20)")] int maxResults = 5) =>
                    await calendarService.ListUpcomingEventsAsync(maxResults),
                "list_upcoming_calendar_events",
                "List upcoming events from Google Calendar with summary, start, and end times."),
            AIFunctionFactory.Create(
                async (
                    [Description("Event summary/title")] string summary,
                    [Description("Event description")] string description,
                    [Description("Event start time (ISO 8601, UTC)")] DateTime start,
                    [Description("Event end time (ISO 8601, UTC)")] DateTime end) =>
                    await calendarService.CreateEventAsync(summary, description, start, end),
                "create_calendar_event",
                "Create a new event in Google Calendar with summary, description, start, and end times."),
            AIFunctionFactory.Create(
                async ([Description("NaturalCommands text, for example: show desktop")] string commandText) =>
                    await naturalCommandsService.ExecuteForAssistantAsync(commandText),
                "run_natural_command",
                "Run a local NaturalCommands command on the machine hosting this bot."),
            AIFunctionFactory.Create(
                (string actionType, IDictionary<string, string> parameters) =>
                {
                    var payload = new
                    {
                        actionType,
                        parameters
                    };
                    return JsonSerializer.Serialize(payload, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                },
                "execute_device_action",
                "Execute an action on the user's Android phone. Supported types: device.open_app, device.open_url, device.navigate, device.scroll, device.media. Returns structured payload for the companion app."),
            AIFunctionFactory.Create(
                async () =>
                {
                    await tickerNotificationService.FlushAsync();
                    return "Ticker notifications flushed to overlay.";
                },
                "show_ticker_notifications",
                "Display queued notifications in the on-screen ticker overlay."),
            AIFunctionFactory.Create(
                async (
                    [Description("The notification text to display")] string message,
                    [Description("Category: info | warning | critical | success")]
                    string category = "info") =>
                {
                    var cat = TickerCategory.Info;
                    if (Enum.TryParse<TickerCategory>(category, true, out var parsed))
                    {
                        cat = parsed;
                    }

                    await tickerNotificationService.EnqueueAndFlushAsync(message, cat);
                    return "Ticker notification sent.";
                },
                "send_ticker_notification",
                "Immediately show a notification in the on-screen ticker overlay."),
            AIFunctionFactory.Create(
                () => clipboardService.GetSetupStatusText(),
                "clipboard_setup_status",
                "Check whether clipboard integration is available on the machine hosting this bot."),
            AIFunctionFactory.Create(
                async ([Description("Optional search term to find a dad joke (for example: 'chicken')")] string? term = null) =>
                    await dadJokeService.GetJokeAsync(term),
                "get_dad_joke",
                "Get a random dad joke or search for a joke containing a keyword."),
            AIFunctionFactory.Create(
                async ([Description("Exact text to copy to the system clipboard")] string text) =>
                    await clipboardService.SetClipboardTextForAssistantAsync(text),
                "set_clipboard_text",
                "Copy text to the system clipboard of the machine hosting this bot. Use this when the user asks to copy, place, or put text on the clipboard."),
            AIFunctionFactory.Create(
                async (
                    [Description("Safe local folder alias: downloads, documents, desktop, or userprofile")] string folderAlias,
                    [Description("Maximum number of files to return")] int maxResults = 20) =>
                    await computerToolsService.ListFilesAsync(folderAlias, maxResults),
                "list_files_in_folder",
                "List visible files in a safe local folder such as Downloads or Documents. Returns the file names and metadata."),
            AIFunctionFactory.Create(
                async (
                    [Description("Safe local folder alias: downloads, documents, desktop, or userprofile")] string folderAlias,
                    [Description("Glob pattern such as 'Axxonlab*' or '*.pdf'")] string pattern,
                    [Description("Maximum number of matches to return")] int maxResults = 20) =>
                    await computerToolsService.SearchFilesAsync(folderAlias, pattern, maxResults),
                "find_files_by_pattern",
                "Search for files by filename pattern inside a safe local folder. Useful for queries like 'Axxonlab*' or '*.pdf'."),
            AIFunctionFactory.Create(
                async ([Description("Safe local folder alias: downloads, documents, desktop, or userprofile")] string folderAlias) =>
                    await computerToolsService.OpenFolderAsync(folderAlias),
                "open_folder",
                "Open a safe local folder in File Explorer for the user."),
            AIFunctionFactory.Create(
                async (
                    [Description("Absolute file path or a relative path inside a safe folder")] string filePath,
                    [Description("Optional folder alias when a relative path is supplied (downloads, documents, desktop, or userprofile)")] string? folderAlias = null) =>
                    await computerToolsService.OpenFileAsync(filePath, folderAlias),
                "open_file",
                "Open a file using the default application on the local machine. Use an absolute path or a relative path with a safe folder alias."),
            AIFunctionFactory.Create(
                async ([Description("Message to display back to the user after the task is complete")] string message) =>
                    await computerToolsService.NotifyUserAsync(message),
                "notify_user",
                "Send a short completion or status notification back to the user once a task has finished."),
            AIFunctionFactory.Create(
                () => desktopAutomationService.GetSetupStatusText(),
                "desktop_control_status",
                "Check whether basic desktop automation is available on the local Windows host."),
            AIFunctionFactory.Create(
                async () =>
                    await desktopAutomationService.GetActiveWindowAsync(),
                "get_active_desktop_window",
                "Return the currently focused desktop window title, process name, and process id."),
            AIFunctionFactory.Create(
                async ([Description("Maximum number of visible windows to list (1-100)")] int maxResults = 20) =>
                    await desktopAutomationService.ListWindowsAsync(maxResults),
                "list_desktop_windows",
                "List visible desktop windows with title, process name, process id, and handle."),
            AIFunctionFactory.Create(
                async ([Description("Window title or process name fragment to focus")] string windowQuery) =>
                    await desktopAutomationService.FocusWindowAsync(windowQuery),
                "focus_desktop_window",
                "Focus a desktop window by matching a fragment of its title or process name."),
            AIFunctionFactory.Create(
                async (
                    [Description("Screen X coordinate in pixels")] int x,
                    [Description("Screen Y coordinate in pixels")] int y,
                    [Description("Mouse button: left, right, or middle")] string button = "left",
                    [Description("Number of clicks to perform")] int clickCount = 1) =>
                    await desktopAutomationService.ClickAsync(x, y, button, clickCount),
                "click_desktop_point",
                "Move the mouse to a screen coordinate and click. Use this as a fallback when a target app has poor accessibility."),
            AIFunctionFactory.Create(
                async ([Description("Text to type into the active desktop window")] string text) =>
                    await desktopAutomationService.TypeTextAsync(text),
                "type_desktop_text",
                "Type text into the currently active desktop window using injected keyboard input."),
            AIFunctionFactory.Create(
                async ([Description("Key sequence such as CTRL+L, ALT+TAB, or CTRL+SHIFT+S; use semicolons to separate multiple steps")] string keySequence) =>
                    await desktopAutomationService.PressKeysAsync(keySequence),
                "press_desktop_keys",
                "Press one or more desktop key combinations using injected keyboard input."),
            AIFunctionFactory.Create(
                async ([Description("Mouse wheel delta; positive scrolls up, negative scrolls down")] int delta) =>
                    await desktopAutomationService.ScrollAsync(delta),
                "scroll_desktop",
                "Scroll the desktop using injected mouse wheel input."),
            AIFunctionFactory.Create(
                async (
                    [Description("Screen X coordinate in pixels")] int x,
                    [Description("Screen Y coordinate in pixels")] int y) =>
                    await desktopAutomationService.MoveMouseAsync(x, y),
                "move_desktop_mouse",
                "Move the mouse pointer to a screen coordinate without clicking."),
            AIFunctionFactory.Create(
                () => webBrowserService.GetSetupStatusText(),
                "web_browser_status",
                "Check whether the web browser (Playwright) integration is available."),
            AIFunctionFactory.Create(
                async ([Description("Full URL to open in the default browser on the host machine")] string url) =>
                    await webBrowserService.OpenInDefaultBrowserAsync(url),
                "open_in_default_browser",
                "Open a URL in the host machine default browser. Use this when the user asks to open a site or app page visually."),
            AIFunctionFactory.Create(
                async ([Description("Full URL to navigate to (e.g. https://upwork.com/search/jobs/?q=Blazor)")] string url) =>
                    await webBrowserService.NavigateAndReadAsync(url),
                "navigate_and_read_page",
                "Navigate to a URL using a real browser and return the readable text content of the page. Use this to visit any website and read its content."),
            AIFunctionFactory.Create(
                async ([Description("YouTube search query (for example: Ukraine the latest)")] string query) =>
                    await webBrowserService.PlayTopYouTubeResultAsync(query, podcastMode: false),
                "play_youtube_top_result",
                "Find the top YouTube result for a query and play it in the host machine default browser with autoplay."),
            AIFunctionFactory.Create(
                async ([Description("Podcast topic or show name (for example: Ukraine war daily briefing)")] string query) =>
                    await webBrowserService.PlayTopYouTubeResultAsync(query, podcastMode: true),
                "play_latest_youtube_podcast",
                "Find and play the top current podcast-style result for a topic. Uses a YouTube Music URL first on the host machine and falls back to YouTube when needed."),
            AIFunctionFactory.Create(
                async ([Description("Spotify search query (for example: Master of Puppets or Metallica latest album)")] string query) =>
                    await webBrowserService.OpenSpotifySearchAsync(query),
                "open_spotify_search",
                "Open Spotify search in the host machine browser for a query. Use this when the user wants Spotify content but exact API-controlled playback is not available."),
            AIFunctionFactory.Create(
                async (
                    [Description("Any clues the user remembers: a partial artist, album, song or podcast name; a lyric fragment; genre; approximate decade; cover description; collaborator; or topic. Do not require an exact title.")] string description,
                    [Description("Optional content type: artist, album, track, podcast, or episode. Leave empty when uncertain.")] string? contentType = null) =>
                    await webBrowserService.SearchSpotifyContentAsync(description, contentType),
                "find_spotify_content",
                "Find Spotify content from incomplete memories or approximate descriptions. Searches Spotify for likely artists, albums, tracks, podcasts or episodes and opens the results in the host browser. Use when the user cannot remember the full name or exact spelling. This searches Spotify's own interface; do not claim to have verified the result list."),
            AIFunctionFactory.Create(
                async ([Description("Artist name to find the latest Spotify album for (for example: Metallica)")] string artistName) =>
                    await webBrowserService.PlayLatestSpotifyAlbumAsync(artistName),
                "play_latest_spotify_album",
                "Find the most likely latest Spotify album for an artist and open it in the host machine browser. This uses browser search/open rather than Spotify API playback control."),
            AIFunctionFactory.Create(
                async ([Description("Optional activity or mood such as coding, studying, contemplation, or deep work. Default is general focus music.")] string? activity = null) =>
                    await webBrowserService.PlaySpotifyFocusMusicAsync(activity),
                "play_spotify_focus_music",
                "Open Spotify results for instrumental focus music without lyrics. Use this for requests like play music to code by, study music, deep work music, or contemplation music."),
            AIFunctionFactory.Create(
                async ([Description("Optional activity or mood such as coding, studying, contemplation, or deep work. Default is general focus music.")] string? activity = null) =>
                    await webBrowserService.PlayYouTubeMusicFocusAsync(activity),
                "play_youtube_music_focus",
                "Open YouTube Music results for instrumental focus music without lyrics. Use this as an alternative to Spotify for focus/concentration music."),
            AIFunctionFactory.Create(
                async (
                    [Description("Optional activity or mood such as coding, studying, contemplation, or deep work. Default is general focus music.")] string? activity = null,
                    [Description("Optional preferred service: 'spotify' (default) or 'youtube music'. Defaults to Spotify with YouTube Music as fallback.")] string? preferredService = null) =>
                    await webBrowserService.PlayFocusMusicAsync(activity, preferredService),
                "play_focus_music",
                "Open focus music on your preferred service (Spotify by default, falling back to YouTube Music). Use this for requests like play music to code by, study music, or contemplation music."),
            AIFunctionFactory.Create(
                async ([Description("Focus assist mode: on, off, priority, alarms") ] string mode) =>
                    await windowsFocusAssistService.SetFocusAssistModeAsync(mode),
                "set_focus_assist_mode",
                "Enable or disable Windows Focus Assist (Windows 11). Mode should be 'on', 'off', 'priority', or 'alarms'."),
            AIFunctionFactory.Create(
                async ([Description("Search query (e.g. Blazor developer jobs Upwork)")] string query) =>
                    await webBrowserService.SearchWebAsync(query),
                "search_web",
                "Search the web using Bing and return the results. Use this to look up information, find jobs, news, or anything else on the internet."),
            AIFunctionFactory.Create(
                async (
                    [Description("Full URL of the page containing the form")] string url,
                    [Description("JSON object mapping form field name/id to value, e.g. {\"firstName\":\"Carla\",\"lastName\":\"Schmid\"}")] string formFieldsJson) =>
                    await webBrowserService.FillWebFormAsync(url, formFieldsJson),
                "fill_web_form",
                "Navigate to a URL and fill in web form fields by their name or id attributes. Provide the fields as a JSON object. NEVER submits — the tab stays open for the user to review and submit manually."),
            AIFunctionFactory.Create(
                async ([Description("Full URL of the page containing the form to inspect")] string url) =>
                    await webBrowserService.ReadWebFormStructureAsync(url),
                "read_web_form_structure",
                "Open a URL in the user's browser (Edge by default) and return the form fields discovered via the accessibility tree. Includes role, label, required status, and available options for each field. Password fields are excluded and flagged. Call this before fill_web_form to discover what fields the form expects."),
            AIFunctionFactory.Create(
                () => webBrowserService.LaunchFormBrowser(),
                "launch_form_browser",
                "Launch Edge with remote debugging enabled so the assistant can fill web forms. Call this FIRST before fill_web_form or conversational_fill. Returns immediately — after Edge opens, the user should log in to any required sites and say 'ready'."),
            AIFunctionFactory.Create(
                async ([Description("Full URL of the page to screenshot")] string url) =>
                    await webBrowserService.TakePageScreenshotAsync(url),
                "take_page_screenshot",
                "Take a screenshot of a page in the user's browser and save it to the logs folder. Returns the file path. Use this to let the user verify a filled form before submitting."),
            AIFunctionFactory.Create(
                async ([Description("Full URL of the page containing the form")] string url,
                       [Description("One or more natural language fill instructions separated by semicolons. Example: 'put John Smith in the full name field; put john@example.com in the email field; set country to UK'")] string instructions) =>
                    await webBrowserService.BatchConversationalFillAsync(url, instructions),
                "batch_fill_form",
                "Fill multiple form fields in a single call based on natural language instructions separated by semicolons. Much faster than calling conversational_fill once per field. Example instructions: 'put John Smith in the full name field; put john@example.com in the email field; set country to UK'. NEVER submits — the tab stays open for the user to review and submit manually."),
            AIFunctionFactory.Create(
                async ([Description("Full URL of the page containing the form")] string url,
                       [Description("Natural language instruction, e.g. 'put John Smith in the full name field'")] string instruction) =>
                    await webBrowserService.ConversationalFillAsync(url, instruction),
                "conversational_fill",
                "Fill a SINGLE form field based on a natural language instruction. Use batch_fill_form instead when filling two or more fields — it is much faster. NEVER submits — the tab stays open for the user to review and submit manually."),
            AIFunctionFactory.Create(
                async () =>
                    await webBrowserService.GetUpworkSessionStatusAsync(),
                "upwork_session_status",
                "Check the current status of the Upwork browser-assisted session and whether a room page is open."),
            AIFunctionFactory.Create(
                async () =>
                    await webBrowserService.OpenUpworkMessagesPortalAsync(),
                "upwork_open_messages_portal",
                "Open Upwork messages in the automation browser for logged-in room workflows. Use this before reading room context or drafting replies."),
            AIFunctionFactory.Create(
                async ([Description("How many latest messages to capture from the current room (1-30)")] int latestMessageCount = 8) =>
                    await webBrowserService.ReadUpworkCurrentRoomContextAsync(latestMessageCount),
                "upwork_read_current_room",
                "Read the currently open Upwork message room context, including room id, counterpart, and latest messages for reply drafting."),
            AIFunctionFactory.Create(
                async (
                    [Description("Reply text to place into the current Upwork room composer")] string replyText,
                    [Description("When true, attempt to click Send after inserting the draft. Use only after explicit user confirmation.")] bool sendNow = false) =>
                    await webBrowserService.ReplyInUpworkCurrentRoomAsync(replyText, sendNow),
                "upwork_reply_current_room",
                "Insert a reply into the current Upwork room composer, and optionally send it after explicit confirmation. In draft mode, the reply text is also copied to clipboard."),
            AIFunctionFactory.Create(
                async (
                    [Description("Keyword to search for across Voice Admin launcher Name, CommandLine, and CategoryName")] string keyword,
                    [Description("Maximum number of results to return (1-100, default 20)")] int? maxResults = null,
                    [Description("When true, return a Telegram-friendly HTML table (preformatted text).") ] bool htmlFormat = false) =>
                    await voiceAdminService.SearchLauncherEntriesAsync(keyword, maxResults, htmlFormat),
                "search_voice_admin_launchers",
                "Search Voice Admin launcher records by keyword. Returns matching launcher entries with their ID, name, command line, arguments, and category. Use this before launching so you have the correct launcher ID. Set htmlFormat=true for Telegram table-style output."),
            AIFunctionFactory.Create(
                async ([Description("Numeric ID of the launcher to start, obtained from a prior search_voice_admin_launchers call")] int launcherId) =>
                    await voiceAdminService.LaunchLauncherByIdAsync(launcherId),
                "launch_voice_admin_launcher",
                "Launch a Voice Admin launcher entry by its numeric ID on the host machine. Always call search_voice_admin_launchers first to confirm the ID unless the user explicitly provides one."),
            // Voice Admin todo operations were removed to avoid confusion with Personal Todos (GitHub Issues).
            // Use the Personal-Todos functions (list_personal_todos, add_personal_todo, complete_personal_todo) instead.
            AIFunctionFactory.Create(
                () => genericDatabaseService.ListSources().Count > 0 ? "configured" : "no sources configured",
                "database_registry_status",
                "Check whether any generic database sources are configured and report status."),
            AIFunctionFactory.Create(
                async ([Description("Optional database alias to select")] string? alias = null) =>
                {
                    if (string.IsNullOrWhiteSpace(alias))
                    {
                        var available = genericDatabaseService.ListSources().Select(s => s.Alias).ToList();
                        return available.Any()
                            ? "Please choose a database alias from: " + string.Join(", ", available)
                            : "No configured databases available.";
                    }

                    var normalized = alias.Trim();
                    if (genericDatabaseService.TryGetSource(normalized, out var source))
                    {
                        return $"Database '{source.Alias}' selected (provider={source.ProviderType}, readOnly={source.ReadOnly}). Use this alias in subsequent commands.";
                    }

                    return $"Alias '{normalized}' is not configured. Current aliases: {string.Join(", ", genericDatabaseService.ListSources().Select(s => s.Alias))}";
                },
                "select_database",
                "Validate and select a configured database alias for future database queries."),
            AIFunctionFactory.Create(
                () =>
                {
                    var sources = genericDatabaseService.ListSources().ToList();
                    if (!sources.Any())
                    {
                        return "No configured databases available.";
                    }
                    var lines = sources.Select((s, index) => $"{index + 1}. {s.Alias} ({s.ProviderType})").ToList();
                    return "Available databases:\n" + string.Join("\n", lines);
                },
                "list_databases",
                "List configured generic database sources with numbered aliases and provider types."),
            AIFunctionFactory.Create(
                async ([Description("Configured database alias or numeric index from list_databases")] string alias) =>
                {
                    if (string.IsNullOrWhiteSpace(alias))
                    {
                        return "No alias provided. Use list_databases to see available indexes and aliases.";
                    }

                    var source = genericDatabaseService.ListSources()
                        .ToList();

                    if (int.TryParse(alias.Trim(), out var index))
                    {
                        if (index < 1 || index > source.Count)
                        {
                            return $"Index {index} is out of range. Use list_databases to view valid indexes.";
                        }
                        alias = source[index - 1].Alias;
                    }

                    var tables = await genericDatabaseService.ListTablesAsync(alias);
                    return tables.Any()
                        ? string.Join("\n", tables.Select((t, i) => $"{i + 1}. {t}"))
                        : $"No tables found for database alias '{alias}', or alias is invalid.";
                },
                "list_tables",
                "List tables and views in a configured database alias (supports numeric index from list_databases)."),
            AIFunctionFactory.Create(
                async ([Description("Configured database alias")] string alias,
                    [Description("Table name; optionally schema.table for SQL Server")] string tableName) =>
                {
                    var columns = await genericDatabaseService.GetTableSchemaAsync(alias, tableName);
                    return columns.Any()
                        ? string.Join("\n", columns.Select(c => $"{c.Name} ({c.DataType}) nullable={c.IsNullable} pk={c.IsPrimaryKey}"))
                        : $"No schema information found for table '{tableName}' in alias '{alias}'.";
                },
                "describe_table_schema",
                "Get table schema including column names, data types, nullability and primary key."),
            AIFunctionFactory.Create(
                async ([Description("Configured database alias")] string alias,
                    [Description("Table name; optionally schema.table for SQL Server")] string tableName) =>
                {
                    var count = await genericDatabaseService.CountRowsAsync(alias, tableName);
                    return $"{count} row(s) in {tableName} (alias {alias}).";
                },
                "count_table_rows",
                "Return number of rows in the named table."),
            AIFunctionFactory.Create(
                async ([Description("Configured database alias")] string alias,
                    [Description("Object name hint (partial or full table name)")] string nameHint) =>
                {
                    var resolved = await genericDatabaseService.ResolveObjectNameAsync(alias, nameHint);
                    return !string.IsNullOrWhiteSpace(resolved)
                        ? $"Resolved table/view name: {resolved} (alias {alias})."
                        : $"Could not resolve table/view name for hint '{nameHint}' in alias '{alias}'.";
                },
                "resolve_table_object",
                "Resolve a requested table or view name to a configured canonical object name for the database alias."),
            AIFunctionFactory.Create(
                async ([Description("Configured database alias")] string alias,
                    [Description("Table name; optionally schema.table for SQL Server")] string tableName,
                    [Description("Maximum number of rows to preview, default 10")] int maxRows = 10) =>
                {
                    var preview = await genericDatabaseService.PreviewRowsAsync(alias, tableName, maxRows);
                    if (!preview.Any())
                    {
                        return $"No preview rows found for table '{tableName}' using alias '{alias}'.";
                    }

                    var lines = new List<string>();
                    var columns = preview.First().Keys.ToArray();
                    lines.Add(string.Join("\t", columns));
                    foreach (var row in preview)
                    {
                        lines.Add(string.Join("\t", columns.Select(c => row[c]?.ToString() ?? "(null)")));
                    }

                    return string.Join("\n", lines);
                },
                "preview_table_rows",
                "Preview up to maxRows from a table in a configured database."),
            AIFunctionFactory.Create(
                async (
                    [Description("Configured database alias")] string alias,
                    [Description("Table name; optionally schema.table for SQL Server")] string tableName,
                    [Description("Optional WHERE clause without the WHERE keyword")] string? whereClause = null,
                    [Description("Maximum number of rows to return, default 50")] int maxRows = 50) =>
                {
                    try
                    {
                        var rows = await genericDatabaseService.QueryTableAsync(alias, tableName, whereClause, maxRows);
                        if (!rows.Any())
                        {
                            return $"No rows returned for {tableName} with alias {alias}.";
                        }

                        var columns = rows.First().Keys.ToArray();
                        var lines = new List<string> { string.Join("\t", columns) };
                        foreach (var row in rows)
                        {
                            lines.Add(string.Join("\t", columns.Select(c => row[c]?.ToString() ?? "(null)")));
                        }

                        return string.Join("\n", lines);
                    }
                    catch (Exception ex)
                    {
                        return $"Error in query_table_rows: {ex.Message}. Stack: {ex.StackTrace}";
                    }
                },
                "query_table_rows",
                "Run a read-only filtered SELECT query on a table (with optional WHERE clause)."),
            AIFunctionFactory.Create(
                async (
                    [Description("Configured database alias")] string alias,
                    [Description("Read-only SQL statement (SELECT or WITH, no writes)")] string sql,
                    [Description("Maximum number of rows to return, default 100")] int maxRows = 100) =>
                {
                    try
                    {
                        if (!SqlSecurityHelper.IsSelectQueryOnly(sql))
                        {
                            return "SQL rejected: only SELECT/with read-only queries are allowed.";
                        }

                        var rows = await genericDatabaseService.ExecuteReadOnlySqlAsync(alias, sql, maxRows);
                        if (!rows.Any())
                        {
                            return "No rows returned (or alias/sql invalid).";
                        }

                        var columns = rows.First().Keys.ToArray();
                        var lines = new List<string> { string.Join("\t", columns) };
                        foreach (var row in rows)
                        {
                            lines.Add(string.Join("\t", columns.Select(c => row[c]?.ToString() ?? "(null)")));
                        }

                        return string.Join("\n", lines);
                    }
                    catch (Exception ex)
                    {
                        return $"Error in execute_read_only_sql: {ex.Message}. Stack: {ex.StackTrace}";
                    }
                },
                "execute_read_only_sql",
                "Execute a read-only SQL statement against the selected database alias (SELECT-only)."),
            AIFunctionFactory.Create(
                async (
                    [Description("Configured database alias")] string alias,
                    [Description("Table name; optionally schema.table for SQL Server")] string tableName,
                    [Description("Optional WHERE clause without the WHERE keyword")] string? whereClause = null,
                    [Description("Maximum number of rows to export (default 100)")] int maxRows = 100,
                    [Description("Optional output filename (without folder, fallback used if missing)")] string? outputFileName = null,
                    [Description("When true, open the generated CSV in VS Code (default true)")] bool openInVsCode = true) =>
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(alias))
                        {
                            return "No database alias provided. Use list_databases to see available aliases.";
                        }

                        if (string.IsNullOrWhiteSpace(tableName))
                        {
                            return "No table name provided. Use list_tables to identify a table name.";
                        }

                        var rows = await genericDatabaseService.QueryTableAsync(alias, tableName, whereClause, maxRows);
                        if (!rows.Any())
                        {
                            return $"No rows returned from '{tableName}' in alias '{alias}'.";
                        }

                        string repoRoot;
                        try
                        {
                            repoRoot = Path.GetFullPath(EnvironmentSettings.ReadString("ASSISTANT_REPO_DIRECTORY", Directory.GetCurrentDirectory()));
                        }
                        catch (Exception ex)
                        {
                            return $"Failed to resolve repository root for CSV export: {ex.Message}";
                        }

                        var exportFolder = Path.Combine(repoRoot, "db_exports");
                        Directory.CreateDirectory(exportFolder);

                        outputFileName = string.IsNullOrWhiteSpace(outputFileName)
                            ? SanitizeFileName($"{alias}_{tableName}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv")
                            : SanitizeFileName(outputFileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? outputFileName : outputFileName + ".csv");

                        var fullPath = Path.Combine(exportFolder, outputFileName);

                        try
                        {
                            File.WriteAllText(fullPath, BuildCsvContent(rows), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                        }
                        catch (Exception ex)
                        {
                            return $"Failed to write CSV file '{fullPath}': {ex.Message}";
                        }

                        if (openInVsCode)
                        {
                            var openResult = await knownFolderExplorerService.OpenFileInVsCodeAsync("repo", Path.Combine("db_exports", outputFileName));
                            return $"CSV exported to {fullPath}. {openResult}";
                        }

                        return $"CSV exported to {fullPath}.";
                    }
                    catch (Exception ex)
                    {
                        return $"Unexpected error exporting CSV: {ex.Message} {Environment.NewLine}{ex.StackTrace}";
                    }
                },
                "export_table_rows_to_csv",
                "Export table query results to CSV and optionally open it in Visual Studio Code."),
            AIFunctionFactory.Create(
                async (
                    [Description("Keyword to search in Talon Commands table")] string keyword,
                    [Description("Maximum number of results to return (1-100, default 20)")] int? maxResults = null,
                    [Description("When true, return a Telegram-friendly HTML table (preformatted text).") ] bool htmlFormat = false) =>
                    await voiceAdminSearchService.SearchTalonCommandsAsync(keyword, maxResults, htmlFormat),
                "search_talon_commands",
                "Read-only search in the Talon Commands table. Use this when the user asks to list or find Talon command records. Set htmlFormat=true for Telegram table-style output."),
            AIFunctionFactory.Create(
                async ([Description("RowId returned by search_talon_commands")] long rowId) =>
                    await voiceAdminSearchService.GetTalonCommandDetailsByRowIdAsync(rowId),
                "get_talon_command_details",
                "Read full Talon command details by RowId, including script/action logic and related metadata such as application and file path."),
            AIFunctionFactory.Create(
                async (
                    [Description("Keyword to search in Custom  intellisense table (snippets)")] string keyword,
                    [Description("Maximum number of results to return (1-100, default 20)")] int? maxResults = null,
                    [Description("When true, return a Telegram-friendly HTML table (preformatted text).") ] bool htmlFormat = false) =>
                    await voiceAdminSearchService.SearchCustomInTeleSenseAsync(keyword, maxResults, htmlFormat),
                "search_custom_in_tele_sense",
                "Read-only search in the Custom intelsense table (snippets). Use this when the user asks to list or find custom intellisense records (snippets). Set htmlFormat=true for Telegram table-style output."),
            AIFunctionFactory.Create(
                async (
                    [Description("Keyword to search in Values table")] string keyword,
                    [Description("Maximum number of results to return (1-100, default 20)")] int? maxResults = null,
                    [Description("When true, return a Telegram-friendly HTML table (preformatted text).") ] bool htmlFormat = false) =>
                    await voiceAdminSearchService.SearchValuesAsync(keyword, maxResults, htmlFormat),
                "search_values_records",
                "Read-only search in the Values table. Use this when the user asks to list or find values records. Set htmlFormat=true for Telegram table-style output."),
            AIFunctionFactory.Create(
                async (
                    [Description("Keyword to search in Transactions table")] string keyword,
                    [Description("Maximum number of results to return (1-100, default 20)")] int? maxResults = null,
                    [Description("When true, return a Telegram-friendly HTML table (preformatted text).") ] bool htmlFormat = false) =>
                    await voiceAdminSearchService.SearchTransactionsAsync(keyword, maxResults, htmlFormat),
                "search_transactions_records",
                "Read-only search in the Transactions table. Use this when the user asks to list or find transaction records. Set htmlFormat=true for Telegram table-style output."),
            AIFunctionFactory.Create(
                async (
                    [Description("Target table name (for example: Talon Commands, Custom in Tele Sense, Values, or Transactions)")] string tableName,
                    [Description("RowId returned by one of the search_* tools")] long rowId,
                    [Description("Exact column name to copy from the selected row")] string columnName) =>
                {
                    var cellRead = await voiceAdminSearchService.ReadCellValueAsync(tableName, rowId, columnName);
                    if (!cellRead.Success || string.IsNullOrWhiteSpace(cellRead.Value))
                    {
                        return cellRead.Message;
                    }

                    var clipboardResult = await clipboardService.SetClipboardTextForAssistantAsync(cellRead.Value);
                    return $"{clipboardResult} Source: {cellRead.Table}.{cellRead.Column} RowId {cellRead.RowId}.";
                },
                "copy_voice_admin_value_to_clipboard",
                "Read a single value from a Voice Admin table row and copy it to clipboard. This is read-only against the database and only writes to local clipboard when requested by the user."),
            AIFunctionFactory.Create(
                () => talonUserDirectoryService.GetSetupStatusText(),
                "talon_user_directory_status",
                "Check whether Talon user-directory read-only file access is configured and available."),
            AIFunctionFactory.Create(
                async (
                    [Description("Optional relative subdirectory inside Talon user root. Leave empty for full root.")] string? relativePath = null,
                    [Description("File search pattern (default *)")] string searchPattern = "*",
                    [Description("When true (default), include subdirectories recursively.")] bool recursive = true,
                    [Description("Maximum number of files to return (1-1000)")] int maxResults = 200) =>
                    await talonUserDirectoryService.ListFilesAsync(relativePath, searchPattern, recursive, maxResults),
                "list_talon_user_files",
                "List files from the Talon user directory in read-only mode. Returns relative file paths and never writes files."),
            AIFunctionFactory.Create(
                async (
                    [Description("Relative file path inside Talon user directory root")] string relativeFilePath,
                    [Description("Maximum number of characters to return (200-50000)")] int maxChars = 12000) =>
                    await talonUserDirectoryService.ReadFileAsync(relativeFilePath, maxChars),
                "read_talon_user_file",
                "Read the content of a file from the Talon user directory in read-only mode."),
            AIFunctionFactory.Create(
                async (
                    [Description("Text to search for (case-insensitive)")] string query,
                    [Description("Optional relative subdirectory inside Talon user root")] string? relativePath = null,
                    [Description("File search pattern (default *)")] string searchPattern = "*",
                    [Description("When true (default), include subdirectories recursively")] bool recursive = true,
                    [Description("Maximum number of matches to return (1-1000)")] int maxResults = 100) =>
                    await talonUserDirectoryService.SearchTextAsync(query, relativePath, searchPattern, recursive, maxResults),
                "search_talon_user_files_text",
                "Search for text in Talon user directory files in read-only mode."),
            AIFunctionFactory.Create(
                async ([Description("Optional relative subdirectory inside Talon user root. Leave empty to open the Talon root.")] string? relativePath = null) =>
                    await talonUserDirectoryService.OpenInExplorerAsync(relativePath),
                "open_talon_user_directory_in_explorer",
                "Open Windows File Explorer at the Talon user directory (or an optional relative subdirectory) on the host machine."),
            AIFunctionFactory.Create(
                () => knownFolderExplorerService.GetSetupStatusText(),
                "known_folder_explorer_status",
                "Show the configured allowlisted folders for Explorer open actions, including Documents, Desktop, Downloads, Pictures, Videos, repo, and repos."),
            AIFunctionFactory.Create(
                async (
                    [Description("Folder alias to open. Allowed values: documents, desktop, downloads, pictures, videos, repo, repos")] string folderAlias,
                    [Description("Optional relative subdirectory inside the selected folder root")] string? relativePath = null) =>
                    await knownFolderExplorerService.OpenInExplorerAsync(folderAlias, relativePath),
                "open_known_folder_in_explorer",
                "Open Windows File Explorer at an allowlisted folder root (documents, desktop, downloads, pictures, videos, repo, repos) or an optional relative subdirectory inside that root."),
            AIFunctionFactory.Create(
                async (
                    [Description("Folder alias to list. Allowed values: documents, desktop, downloads, pictures, videos, repo, repos")] string folderAlias,
                    [Description("Optional relative subdirectory inside the selected folder root")] string? subPath = null,
                    [Description("Optional file search filter (e.g. *.pdf, *.txt). Default is *.")] string? fileFilter = null,
                    [Description("Maximum number of files to return (1-500). Default 50.")] int maxResults = 50) =>
                    await knownFolderExplorerService.ListFilesAsync(folderAlias, subPath, fileFilter, maxResults),
                "list_known_folder_files",
                "List files in a known folder (documents, desktop, downloads, pictures, videos, repo, repos) with relative paths, size, and last modified date."),
            AIFunctionFactory.Create(
                async (
                    [Description("Folder alias containing the file. Allowed values: documents, desktop, downloads, pictures, videos, repo")] string folderAlias,
                    [Description("Relative file path inside the selected folder root (for example: PersonalityProfile.cs or subfolder/file.txt)")] string relativeFilePath) =>
                    await knownFolderExplorerService.OpenFileInVsCodeAsync(folderAlias, relativeFilePath),
                "open_file_in_vscode",
                "Open a specific file in Visual Studio Code on the host machine. Use the folder alias and a relative path to identify the file. Always use this tool when the user asks to open, view, or edit a file in VS Code or in the editor."),
            AIFunctionFactory.Create(
                () => podcastSubscriptionsService.ListAllSubscriptions(),
                "list_subscribed_podcasts",
                "List all subscribed podcast shows with their search terms. Returns podcast names that can be used with play_podcast_episode."),
            AIFunctionFactory.Create(
                async (
                    [Description("Exact podcast name from list_subscribed_podcasts")] string podcastName,
                    [Description("Episode number counting from latest (1=most recent, 2=second latest, etc). Default 1")] int episodeNumber = 1) =>
                    await PlayPodcastEpisodeAsync(podcastName, episodeNumber, podcastSubscriptionsService, webBrowserService),
                "play_podcast_episode",
                "Play a specific episode of a subscribed podcast. Use list_subscribed_podcasts first to get valid names. Episode 1 is the latest. Podcast playback prefers YouTube Music URLs and falls back to YouTube if needed."),
            AIFunctionFactory.Create(
                async (
                    [Description("Keyword to search for in clipboard history")] string keyword,
                    [Description("Maximum number of results to return (1-50)")] int? maxResults = null,
                    [Description("When true, return Telegram-compatible preformatted table text (<pre>). Telegram does not support true <table> tags.") ] bool htmlFormat = false) =>
                    await clipboardHistoryService.SearchAsync(keyword, CancellationToken.None, htmlFormat),
                "search_clipboard_history",
                "Search the clipboard history for entries matching a keyword. Returns entries with timestamps and truncated content snippets from the last 21 days. Set htmlFormat=true for Telegram preformatted table-style output."),
            AIFunctionFactory.Create(
                async ([Description("When true, return Telegram-compatible preformatted table text (<pre>). Telegram does not support true <table> tags.") ] bool htmlFormat = false) =>
                    await clipboardHistoryService.GetTodayEntriesAsync(CancellationToken.None, htmlFormat),
                "get_clipboard_history_today",
                "Get all clipboard history entries recorded today. Shows timestamps and content snippets. Includes both assistant-copied and manually-monitored entries. Set htmlFormat=true for Telegram preformatted table-style output."),
            AIFunctionFactory.Create(
                () => gitHubTodosService.GetSetupStatusText(),
                "personal_todos_status",
                "Check whether the Personal Todos GitHub integration is configured (requires GITHUB_PERSONAL_TODOS_TOKEN and GITHUB_TODOS_REPO env vars)."),
            AIFunctionFactory.Create(
                async (
                    [Description("Optional GitHub label to filter by (e.g. project name or priority). Leave empty for all.")] string? label = null,
                    [Description("Maximum number of open todos to return (1-100, default 20)")] int maxResults = 20,
                    [Description("When true (default), return a Telegram-friendly preformatted table.")] bool htmlFormat = true) =>
                    await gitHubTodosService.ListOpenIssuesAsync(label, maxResults, htmlFormat),
                "list_personal_todos",
                "List open personal todos stored as GitHub Issues in the Personal-Todos repository. Optionally filter by label. Returns issue number, title, and labels."),
            AIFunctionFactory.Create(
                async (
                    [Description("Todo title (required)")] string title,
                    [Description("Optional longer description or detail for the todo body")] string? body = null,
                    [Description("Optional label / project category to apply (e.g. Work, Personal, Finance)")] string? label = null) =>
                {
                    // Heuristic guard: if the provided title looks like a raw voice transcript (very long, multiple sentences,
                    // or contains markers like "with the following title"), return a proposal JSON instead of creating the issue.
                    var normalized = VoiceInputNormalizer.NormalizeTranscript(title ?? string.Empty);
                    var looksLikeTranscript = false;
                    if ((normalized?.Length ?? 0) > 80)
                        looksLikeTranscript = true;
                    if (System.Text.RegularExpressions.Regex.IsMatch(normalized ?? string.Empty, "\\band the following description\\b|\\bwith the following title\\b|\\bdescription\\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        looksLikeTranscript = true;
                    var sentenceCount = (normalized ?? string.Empty).Split(new[] { '.', '!', '?' }, System.StringSplitOptions.RemoveEmptyEntries).Length;
                    if (sentenceCount > 1)
                        looksLikeTranscript = true;

                    if (looksLikeTranscript && string.IsNullOrWhiteSpace(body))
                    {
                        var (proposedTitle, proposedBody) = VoiceIssueParser.ExtractTitleBody(normalized ?? string.Empty);
                        var proposal = new { requiresConfirmation = true, proposedTitle = proposedTitle, proposedBody = proposedBody, label = label };
                        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
                        return JsonSerializer.Serialize(proposal, options);
                    }

                    if (string.IsNullOrWhiteSpace(title))
                        return "Error: title is required to create a todo.";
                    
                    return await gitHubTodosService.AddTodoAsync(title, body, label);
                },
                "add_personal_todo",
                "Add a new personal todo as a GitHub Issue in the Personal-Todos repository. If the user gives freeform text, generate a concise title (prefer under 60 chars) summarizing the action and place remaining details into the body. If the user already provides a short title and optional body, use them verbatim. Optionally include a label."),
            AIFunctionFactory.Create(
                async (
                    [Description("Raw transcript text from Whisper/Talon to parse into a proposed todo title/body")] string rawTranscript,
                    [Description("Optional label / project category to apply (e.g. Work, Personal, Finance)")] string? label = null) =>
                {
                    var normalized = VoiceInputNormalizer.NormalizeTranscript(rawTranscript ?? string.Empty);
                    var (title, body) = VoiceIssueParser.ExtractTitleBody(normalized);
                    var payload = new { Title = title, Body = body, Label = label };
                    var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
                    return JsonSerializer.Serialize(payload, options);
                },
                "add_personal_todo_via_voice",
                "Parse a raw voice transcript into a proposed todo title and body. Returns a JSON object {title, body, label}. Do NOT create the issue; return the proposed title and body for user confirmation before calling add_personal_todo."),
            AIFunctionFactory.Create(
                async (
                    [Description("Issue number from list_personal_todos (e.g. 3)")] int issueNumber,
                    [Description("New title for the todo (leave null to keep existing title)")] string? newTitle = null,
                    [Description("New body / description for the todo (leave null to keep existing body)")] string? newBody = null) =>
                    await gitHubTodosService.UpdateTodoAsync(issueNumber, newTitle, newBody),
                "update_personal_todo",
                "Edit the title or description of an existing personal todo by its issue number. Use list_personal_todos to get the correct issue number first."),
            AIFunctionFactory.Create(
                async ([Description("Issue number from list_personal_todos to mark as done and close")] int issueNumber) =>
                    await gitHubTodosService.CloseTodoAsync(issueNumber),
                "complete_personal_todo",
                "Mark a personal todo as complete by closing the GitHub Issue. Use list_personal_todos to find the issue number first.")
        };

        // Defense-in-depth: filter out any tools that are deprecated or explicitly related
        // to legacy Voice Admin todo write operations so models cannot discover them.
        var filtered = tools.Where(t =>
        {
            try
            {
                var name = t.Name ?? string.Empty;
                var desc = t.Description ?? string.Empty;

                if (name.IndexOf("voice_admin", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;

                if (desc.IndexOf("deprecated", StringComparison.OrdinalIgnoreCase) >= 0
                    || desc.IndexOf("removed", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }
            catch
            {
                // be conservative: if anything goes wrong, keep the tool
            }

            return true;
        }).ToList();

        return filtered.Select(t => t.AsDeclarationOnly()).ToList();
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
}
