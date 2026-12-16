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
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var pipe = new NamedPipeServerStream(
                PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken);
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true) { AutoFlush = true };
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
                        await writer.WriteLineAsync("The annotation command was empty.");
                    else
                    {
                        var result = await overlay.Dispatcher.InvokeAsync(() => overlay.Apply(command));
                        await writer.WriteLineAsync(result);
                    }
                }
                catch (JsonException)
                {
                    await writer.WriteLineAsync("The annotation command was not valid JSON.");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException)
            {
                // A client disconnected; accept the next command.
            }
            catch (ObjectDisposedException)
            {
                // The widget is shutting down.
                break;
            }
        }
    }
}
