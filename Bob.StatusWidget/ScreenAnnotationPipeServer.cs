using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Bob.StatusWidget;

internal sealed class ScreenAnnotationPipeServer
{
    private const string PipeName = "BobScreenAnnotations";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task RunAsync(ScreenAnnotationOverlayWindow overlay, CancellationToken cancellationToken = default)
    {
        Log("Annotation pipe server starting.");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                Log("Waiting for an annotation command.");
                await pipe.WaitForConnectionAsync(cancellationToken);

                using var reader = new StreamReader(pipe, Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false),
                    bufferSize: 1024, leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(line))
                {
                    await writer.WriteLineAsync("No annotation command was received.");
                    continue;
                }

                try
                {
                    var command = JsonSerializer.Deserialize<ScreenAnnotationOverlayWindow.AnnotationCommand>(line, JsonOptions);
                    if (command is null)
                    {
                        await writer.WriteLineAsync("The annotation command was empty.");
                        continue;
                    }

                    var result = await overlay.Dispatcher.InvokeAsync(() => overlay.Apply(command));
                    await writer.WriteLineAsync(result);
                    Log($"Handled annotation command '{command.Type}': {result}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log($"Annotation command failed: {ex}");
                    try
                    {
                        await writer.WriteLineAsync($"The annotation command failed: {ex.Message}");
                    }
                    catch (IOException) { }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"Annotation pipe server error; it will retry: {ex}");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        Log("Annotation pipe server stopped.");
    }

    private static void Log(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Bob", "Logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "screen-annotation-widget.log"),
                $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never prevent the widget from running.
        }
    }
}
