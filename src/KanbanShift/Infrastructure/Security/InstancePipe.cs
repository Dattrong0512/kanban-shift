using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Security;

/// <summary>
/// Named pipe used by a second launch to ask the running instance to open a new browser tab (D12).
/// Current-user only (PipeOptions.CurrentUserOnly); one command (`open-browser`); never returns a token.
/// </summary>
public sealed class InstancePipeServer(InstanceIdentity identity, BrowserLauncher browser, ILogger<InstancePipeServer> logger) : BackgroundService
{
    public const int MaxRequestBytes = 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(identity.PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var response = await HandleAsync(server, timeout.Token).ConfigureAwait(false);
                var bytes = Encoding.UTF8.GetBytes(response + "\n");
                await server.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
                await server.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                logger.LogDebug("Instance pipe client error: {Error}", ex.Message);
            }
        }
    }

    private async Task<string> HandleAsync(Stream s, CancellationToken ct)
    {
        var buffer = new byte[MaxRequestBytes];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) break;
            read += n;
            if (Array.IndexOf(buffer, (byte)'\n', 0, read) >= 0) break;
        }
        string? command = null;
        try
        {
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, read).ToArray().AsSpan().TrimEnd((byte)'\n').ToArray());
            command = doc.RootElement.TryGetProperty("command", out var c) ? c.GetString() : null;
        }
        catch (JsonException) { }

        if (command != "open-browser") return """{"ok":false,"error":"unsupported command"}""";
        browser.OpenNewSession();
        return """{"ok":true}""";
    }
}

public static class InstancePipeClient
{
    /// <returns>true when the running instance accepted the request.</returns>
    public static async Task<bool> SendOpenBrowserAsync(InstanceIdentity identity, TimeSpan timeout)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", identity.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var cts = new CancellationTokenSource(timeout);
            await client.ConnectAsync(cts.Token).ConfigureAwait(false);
            await client.WriteAsync("""{"command":"open-browser"}"""u8.ToArray().Concat("\n"u8.ToArray()).ToArray(), cts.Token).ConfigureAwait(false);
            await client.FlushAsync(cts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(client, Encoding.UTF8);
            var line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            return line?.Contains("\"ok\":true", StringComparison.Ordinal) == true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
