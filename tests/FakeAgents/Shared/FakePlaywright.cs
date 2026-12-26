using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace FakeAgents;

/// <summary>
/// Playwright CLI double. The fake claude.exe acts as it when PLAYWRIGHT_CLI_SESSION is set, as KanbanShift always does. Like the real CLI,
/// <c>open</c> leaves a background process behind and files go to the working directory. It never ends that process by itself, so a test can
/// see that KanbanShift does. Every session has its own configuration and background process. fake-state.json: <c>leak</c> lets the browser reach any address.
/// <c>--serve port</c> is a small web app to test.
/// </summary>
internal static class FakePlaywright
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private const string Page =
        "<!doctype html><title>App</title><label>Name <input></label><label>Color <select><option>Red</option><option>Blue</option></select></label>"
        + "<label>Agree <input type=checkbox></label><button onclick=\"document.title = confirm('Sure?') ? 'Saved' : 'Kept'\">Save</button>";

    public static bool IsActive => Environment.GetEnvironmentVariable("PLAYWRIGHT_CLI_SESSION") is { Length: > 0 }
        || Environment.GetCommandLineArgs().Contains("install-browser");

    private static string ConfigFile => Path.Combine(FakeIo.Dir, $"fake-browser-{Environment.GetEnvironmentVariable("PLAYWRIGHT_CLI_SESSION")}.json");

    private static string PageFile => Path.Combine(Environment.CurrentDirectory, "fake-page.txt");

    public static async Task<int> RunAsync(string[] args)
    {
        var command = args.First(a => !a.StartsWith('-'));
        var rest = args.SkipWhile(a => a != command).Skip(1).ToArray();
        switch (command)
        {
            case "install-browser":
                var browser = Path.Combine(Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH")!, "chromium_headless_shell-1");
                Directory.CreateDirectory(browser);
                File.WriteAllText(Path.Combine(browser, "INSTALLATION_COMPLETE"), "");
                return 0;
            case "open":
                return Open(rest);
            case "goto":
                return await GotoAsync(rest[0]).ConfigureAwait(false);
            case "snapshot":
                Console.WriteLine($"- generic: {(File.Exists(PageFile) ? await File.ReadAllTextAsync(PageFile).ConfigureAwait(false) : "blank")}\n- button \"Save\" [ref=e1]");
                return 0;
            case "screenshot":
                await File.WriteAllBytesAsync(Path.Combine(Environment.CurrentDirectory, rest[0]["--filename=".Length..]), Convert.FromBase64String(Png)).ConfigureAwait(false);
                return 0;
            case "console":
                Console.WriteLine("[error] Save failed, Authorization: Bearer abcdefghijklmnopqrstuvwxyz123456");
                return 0;
            case "click" when rest[0] == "e99":
                Console.WriteLine("Ref e99 not found in the current page snapshot.");
                return 1;
            case "click" or "fill" or "press" or "select" or "check" or "uncheck" or "hover" or "resize" or "go-back" or "requests" or "close":
                return 0;
            default:
                Console.WriteLine("Unknown command: " + command);
                return 1;
        }
    }

    private static int Open(string[] rest)
    {
        if (rest.FirstOrDefault(a => a.StartsWith("--config=", StringComparison.Ordinal)) is not { } config || !File.Exists(config["--config=".Length..]))
        {
            Console.WriteLine("No configuration.");
            return 1;
        }

        File.Copy(config["--config=".Length..], ConfigFile, overwrite: true);
        using var daemon = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--sleep-child")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            InheritedHandles = [],
        })!;
        File.AppendAllText(Path.Combine(FakeIo.Dir, "fake-daemons.txt"), daemon.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
        return 0;
    }

    private static async Task<int> GotoAsync(string url)
    {
        var bypass = JsonNode.Parse(await File.ReadAllTextAsync(ConfigFile).ConfigureAwait(false))!
            ["browser"]!["launchOptions"]!["args"]!.AsArray().Select(a => a!.GetValue<string>()).Single(a => a.StartsWith("--proxy-bypass-list=", StringComparison.Ordinal));
        var uri = new Uri(url);
        if (!FakeIo.Flag("leak", false) && !bypass["--proxy-bypass-list=".Length..].Split(';').Contains($"{uri.Host}:{uri.Port}"))
        {
            Console.WriteLine("Error: net::ERR_PROXY_CONNECTION_FAILED at " + url);
            return 1;
        }

        using var client = new TcpClient();
        await client.ConnectAsync(uri.Host, uri.Port).ConfigureAwait(false);
        await File.WriteAllTextAsync(PageFile, url).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Answers every request with 200 until it is killed.</summary>
    public static async Task<int> ServeAsync(int port)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine("Listening, password=hunter2hunter2");
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            try
            {
                var stream = client.GetStream();
                _ = await stream.ReadAsync(new byte[4096]).ConfigureAwait(false);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {Page.Length}\r\nConnection: close\r\n\r\n{Page}")).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // The caller only checked that the port answers.
            }
        }
    }
}

/// <summary>Calls the MCP tools of a scenario ("mcp": [{name, arguments}]) as Claude Code would, and logs each answer to fake-events.jsonl.</summary>
internal static class FakeMcp
{
    public static async Task CallAllAsync(JsonArray calls, string[] args)
    {
        var allowed = (FakeIo.ArgValue(args, "--allowedTools") ?? "").Split(',');
        var server = JsonNode.Parse(await File.ReadAllTextAsync(FakeIo.ArgValue(args, "--mcp-config")!).ConfigureAwait(false))!["mcpServers"]!["kanbanshift"]!;
        using var http = new HttpClient();
        foreach (var call in calls.OfType<JsonObject>())
        {
            var name = call["name"]!.GetValue<string>();
            var answer = allowed.Contains("mcp__kanbanshift__" + name)
                ? await CallAsync(http, server, call).ConfigureAwait(false)
                : new JsonObject
                {
                    ["denied"] = true,
                };
            answer["name"] = name;
            FakeIo.LogEvent("mcp", answer);
        }
    }

    private static async Task<JsonObject> CallAsync(HttpClient http, JsonNode server, JsonObject call)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, server["url"]!.GetValue<string>())
        {
            Content = new StringContent(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = call["name"]!.DeepClone(),
                    ["arguments"] = call["arguments"]?.DeepClone() ?? new JsonObject(),
                },
            }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", server["headers"]!["Authorization"]!.GetValue<string>());
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        using var response = await http.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        var data = body.Split('\n').FirstOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?[5..] ?? body;
        var result = JsonNode.Parse(data)!["result"];
        return new JsonObject
        {
            ["isError"] = result?["isError"]?.DeepClone() ?? false,
            ["text"] = result?["content"]?[0]?["text"]?.DeepClone() ?? body,
        };
    }
}
