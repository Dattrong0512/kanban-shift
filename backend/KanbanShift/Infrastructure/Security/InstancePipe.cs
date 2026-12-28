using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Security;

/// <summary>
/// Named pipe used by later launches / CLI commands to talk to the running instance (D12).
/// Current-user only (PipeOptions.CurrentUserOnly). Commands: `open-browser` (optional projectPath), `open-desktop` (desktopExe), `status`,
/// `stop` (optional whenIdle, keepTerminals, terminalProtocol). Only `open-desktop` returns an address that signs in, once, like the one a browser gets.
/// </summary>
public sealed class InstancePipeServer(InstanceIdentity identity, BrowserLauncher browser, LaunchContext launch, AppInfo info,
    LocalEndpoint endpoint, AppStop stop, ILogger<InstancePipeServer> logger) : BackgroundService
{
    public const int MaxRequestBytes = 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // On macOS the servers of one name share a socket, and closing the last server drops every client that waits for its turn.
        // This one never takes a client: it keeps the socket open between two commands. On Windows a client waits for the next pipe by itself.
        await using var keepsSocketOpen = OperatingSystem.IsWindows() ? null : CreateServer();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var server = CreateServer();
                await server.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var response = await HandleAsync(server, timeout.Token).ConfigureAwait(false);
                var bytes = Encoding.UTF8.GetBytes(response + "\n");
                await server.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
                await server.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                logger.LogDebug("Instance pipe client error: {Error}", ex.Message);
            }
        }
    }

    /// <summary>On Windows a limit of one also makes sure that no other program already owns the name.</summary>
    private NamedPipeServerStream CreateServer() =>
        new(identity.PipeName, PipeDirection.InOut, OperatingSystem.IsWindows() ? 1 : 2,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task<string> HandleAsync(Stream s, CancellationToken ct)
    {
        var buffer = new byte[MaxRequestBytes];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            read += n;
            if (Array.IndexOf(buffer, (byte)'\n', 0, read) >= 0)
            {
                break;
            }
        }
        string? command = null, projectPath = null, desktopExe = null;
        bool whenIdle = false, keepTerminals = false;
        var terminalProtocol = 0;
        try
        {
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, read).ToArray().AsSpan().TrimEnd((byte)'\n').ToArray());
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                command = doc.RootElement.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                projectPath = doc.RootElement.TryGetProperty("projectPath", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                desktopExe = doc.RootElement.TryGetProperty("desktopExe", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                whenIdle = doc.RootElement.TryGetProperty("whenIdle", out var idle) && idle.ValueKind == JsonValueKind.True;
                keepTerminals = doc.RootElement.TryGetProperty("keepTerminals", out var keep) && keep.ValueKind == JsonValueKind.True;
                terminalProtocol = doc.RootElement.TryGetProperty("terminalProtocol", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var number) ? number : 0;
            }
        }
        catch (JsonException)
        {
        }

        switch (command)
        {
            case "open-browser":
                launch.SuggestProject(projectPath);
                browser.OpenNewSession();
                return """{"ok":true}""";
            case "open-desktop":
                launch.UseDesktop(desktopExe);
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    url = browser.NewSessionUrl(),
                    version = info.Snapshot().Version,
                    pid = Environment.ProcessId,
                });
            case "status":
                var snap = info.Snapshot();
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    version = snap.Version,
                    pid = Environment.ProcessId,
                    url = endpoint.Origin,
                    startedAt = snap.StartedAt,
                    workingSetMb = snap.WorkingSetMb,
                    dataRoot = info.Paths.Root,
                });
            case "stop":
                if (whenIdle && await stop.BusyForUpdateAsync(terminalProtocol, ct).ConfigureAwait(false) is { Count: > 0 } busy)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        stopped = false,
                        busy = busy.Take(20),
                    });
                }

                _ = Task.Delay(200, CancellationToken.None).ContinueWith(_ => stop.Stop(keepTerminals), TaskScheduler.Default);
                return """{"ok":true,"stopped":true}""";
            default:
                return """{"ok":false,"error":"unsupported command"}""";
        }
    }
}

public static class InstancePipeClient
{
    /// <returns>true when the running instance accepted the request.</returns>
    public static async Task<bool> SendOpenBrowserAsync(InstanceIdentity identity, TimeSpan timeout, string? projectPath = null)
    {
        using var doc = await SendAsync(identity, new
        {
            command = "open-browser",
            projectPath
        }, timeout).ConfigureAwait(false);
        return IsOk(doc);
    }

    /// <summary>Sends one command; returns the parsed reply or null when no instance answered.</summary>
    public static async Task<JsonDocument?> SendAsync(InstanceIdentity identity, object request, TimeSpan timeout)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", identity.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var cts = new CancellationTokenSource(timeout);
            await client.ConnectAsync(cts.Token).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n");
            if (bytes.Length > InstancePipeServer.MaxRequestBytes)
            {
                return null;
            }

            await client.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
            await client.FlushAsync(cts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(client, Encoding.UTF8);
            var line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            return line is null ? null : JsonDocument.Parse(line);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static bool IsOk(JsonDocument? doc) =>
        doc is not null && doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
}
