using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

internal sealed class ScreenAnnotationService
{
    private const string PipeName = "BobScreenAnnotations";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<string> HighlightRegionAsync(int x, int y, int width, int height, string color = "Red", int durationSeconds = 0) =>
        SendAsync(new AnnotationCommand("rectangle", x, y, width, height, color, null, durationSeconds));

    public Task<string> DrawArrowAsync(int startX, int startY, int endX, int endY, string color = "Red", int durationSeconds = 0) =>
        SendAsync(new AnnotationCommand("arrow", startX, startY, endX, endY, color, null, durationSeconds));

    public Task<string> AddLabelAsync(int x, int y, string text, string color = "Yellow", int durationSeconds = 0) =>
        SendAsync(new AnnotationCommand("label", x, y, 0, 0, color, text, durationSeconds));

    public Task<string> ClearAsync() =>
        SendAsync(new AnnotationCommand("clear", 0, 0, 0, 0, "Red", null, 0));

    public Task<string> GetStatusAsync() =>
        Task.FromResult(OperatingSystem.IsWindows()
            ? "Screen annotations are provided by the Bob Status Widget. Make sure Bob and the Bob Activity widget are running."
            : "Screen annotations are only available on Windows.");

    private static async Task<string> SendAsync(AnnotationCommand command)
    {
        if (!OperatingSystem.IsWindows())
            return "Screen annotations are only available on Windows.";

        if (!IsValid(command, out var error))
            return error;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token);

            using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(JsonSerializer.Serialize(command, JsonOptions));
            var response = await reader.ReadLineAsync(timeout.Token);
            return response ?? "The annotation overlay closed before confirming the request.";
        }
        catch (OperationCanceledException)
        {
            return "The annotation overlay is not responding. Check that the Bob Activity widget is running.";
        }
        catch (IOException ex)
        {
            return $"Could not reach the annotation overlay: {ex.Message}";
        }
        catch (Exception ex)
        {
            return $"Could not create the screen annotation: {ex.Message}";
        }
    }

    private static bool IsValid(AnnotationCommand command, out string error)
    {
        error = string.Empty;
        if (command.DurationSeconds is < 0 or > 600)
            error = "Annotation duration must be between 0 and 600 seconds (0 means keep it visible until cleared).";
        else if (command.Color is not ("Red" or "Orange" or "Yellow" or "Green" or "Blue" or "Cyan" or "Magenta" or "White"))
            error = "Choose a supported annotation colour: Red, Orange, Yellow, Green, Blue, Cyan, Magenta, or White.";
        else if (command.Type == "rectangle" && (command.C < 1 || command.D < 1 || command.C > 10000 || command.D > 10000))
            error = "Rectangle width and height must be between 1 and 10000 pixels.";
        else if (command.Type == "label" && (string.IsNullOrWhiteSpace(command.Text) || command.Text.Length > 160))
            error = "A label must contain between 1 and 160 characters.";
        else if (command.Type == "arrow" && (Math.Abs((long)command.C - command.A) > 20000 || Math.Abs((long)command.D - command.B) > 20000))
            error = "Arrow coordinates are outside the supported screen range.";
        else if (command.Type is not ("rectangle" or "arrow" or "label" or "clear"))
            error = "Unknown annotation type.";
        return error.Length == 0;
    }

    private sealed record AnnotationCommand(
        string Type, int A, int B, int C, int D, string Color, string? Text, int DurationSeconds);
}
