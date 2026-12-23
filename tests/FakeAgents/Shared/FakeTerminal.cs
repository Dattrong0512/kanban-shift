using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace FakeAgents;

/// <summary>
/// Interactive ConPTY test double shared by FakeClaude and FakeCodex.
/// Supports echo, window-size reporting, multi-megabyte scrollback bursts, env inspection,
/// real /mcp/agent bearer-token probing, grandchild spawning (for Job Object tree-kill tests), and clean exit.
/// </summary>
internal static class FakeTerminal
{
    public static async Task<int> RunAsync(string provider, string[] args)
    {
        try
        {
            Console.InputEncoding = Encoding.UTF8;
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (IOException)
        {
            // Redirected non-console stream.
        }

        var (cols, rows) = SafeSize();
        var mcpConfigPath = FakeIo.ArgValue(args, "--mcp-config");
        var hasMcpConfig = mcpConfigPath is not null && File.Exists(mcpConfigPath);
        var hasMcpEnv = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KANBANSHIFT_MCP_TOKEN"));
        Console.WriteLine(
            $"FAKE_TERM_READY provider={provider} cols={cols} rows={rows} mcpConfig={(hasMcpConfig ? "present" : "absent")} mcpEnv={(hasMcpEnv ? "present" : "absent")} args={string.Join('|', args)}");
        Console.Out.Flush();

        while (true)
        {
            var line = await Console.In.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                return 0;
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Equals("PING", StringComparison.Ordinal))
            {
                Console.WriteLine("PONG");
            }
            else if (line.StartsWith("ECHO ", StringComparison.Ordinal))
            {
                Console.WriteLine("ECHOED:" + line[5..]);
            }
            else if (line.Equals("SIZE", StringComparison.Ordinal))
            {
                var (w, h) = SafeSize();
                Console.WriteLine($"SIZE:{w}x{h}");
            }
            else if (line.StartsWith("ENV:", StringComparison.Ordinal))
            {
                var name = line[4..];
                var present = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name));
                Console.WriteLine($"ENV:{name}={(present ? "present" : "absent")}");
            }
            else if (line.Equals("PASTE_MODE", StringComparison.Ordinal))
            {
                Console.Write("\u001b[?2004h");
            }
            else if (line.StartsWith("BURST:", StringComparison.Ordinal) && int.TryParse(line[6..], out var targetBytes))
            {
                WriteBurst(targetBytes);
            }
            else if (line.Equals("SPAWN_CHILD", StringComparison.Ordinal))
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe))
                {
                    Console.WriteLine("CHILD_ERR:no_exe");
                }
                else
                {
                    var child = Process.Start(new ProcessStartInfo(exe, "--sleep-child")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    Console.WriteLine(child is null ? "CHILD_ERR:start_failed" : $"CHILD_PID:{child.Id}");
                    child?.Dispose();
                }
            }
            else if (line.Equals("MCP_CALL", StringComparison.Ordinal))
            {
                await ProbeMcpAsync(provider, args).ConfigureAwait(false);
            }
            else if (line.StartsWith("EXIT:", StringComparison.Ordinal) && int.TryParse(line[5..], out var code))
            {
                Console.WriteLine($"BYE:{code}");
                Console.Out.Flush();
                return code;
            }
            else
            {
                Console.WriteLine("UNKNOWN:" + line);
            }

            Console.Out.Flush();
        }
    }

    /// <summary>
    /// Writes the burst in large blocks. Each console write is a synchronous handoff to conhost, so one write per line
    /// waits for a CPU slot thousands of times on a busy machine. Console.Out does not help: it splits text into 256-byte writes.
    /// </summary>
    private static void WriteBurst(int targetBytes)
    {
        const int blockBytes = 16 * 1024;
        var payload = new string('X', 200);
        var block = new StringBuilder();
        var written = 0;
        var lineNum = 0;
        using var stdout = Console.OpenStandardOutput();
        while (written < targetBytes)
        {
            lineNum++;
            var text = $"BURST_{lineNum:D6}_{payload}\r\n";
            block.Append(text);
            written += text.Length;
            if (block.Length >= blockBytes)
            {
                stdout.Write(Encoding.UTF8.GetBytes(block.ToString()));
                block.Clear();
            }
        }

        block.Append($"BURST_DONE:{lineNum}\r\n");
        stdout.Write(Encoding.UTF8.GetBytes(block.ToString()));
        stdout.Flush();
    }

    private static async Task ProbeMcpAsync(string provider, string[] args)
    {
        string? url = null;
        string? token = null;
        if (provider == "claude")
        {
            var path = FakeIo.ArgValue(args, "--mcp-config");
            if (path is not null && File.Exists(path))
            {
                var doc = JsonNode.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false));
                var server = doc?["mcpServers"]?["kanbanshift"];
                url = server?["url"]?.GetValue<string>();
                var auth = server?["headers"]?["Authorization"]?.GetValue<string>();
                if (auth is not null && auth.StartsWith("Bearer ", StringComparison.Ordinal))
                {
                    token = auth["Bearer ".Length..];
                }
            }
        }
        else
        {
            string? envName = null;
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (args[i] != "-c")
                {
                    continue;
                }

                var val = args[i + 1];
                if (val.StartsWith("mcp_servers.kanbanshift.url=", StringComparison.Ordinal))
                {
                    url = val["mcp_servers.kanbanshift.url=".Length..].Trim('"');
                }
                else if (val.StartsWith("mcp_servers.kanbanshift.bearer_token_env_var=", StringComparison.Ordinal))
                {
                    envName = val["mcp_servers.kanbanshift.bearer_token_env_var=".Length..].Trim('"');
                }
            }

            if (!string.IsNullOrWhiteSpace(envName))
            {
                token = Environment.GetEnvironmentVariable(envName);
            }
        }

        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token))
        {
            Console.WriteLine("MCP_RESULT:missing_config");
            return;
        }

        using var http = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Content = new StringContent(
            """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
            Encoding.UTF8,
            "application/json");
        using var res = await http.SendAsync(req).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
        var hasTool = body.Contains("kanbanshift_get_ticket_context", StringComparison.Ordinal);
        Console.WriteLine($"MCP_RESULT:{(int)res.StatusCode}:hasTool={hasTool}");
    }

    private static (int Width, int Height) SafeSize()
    {
        try
        {
            return (Console.WindowWidth, Console.WindowHeight);
        }
        catch (IOException)
        {
            return (0, 0);
        }
    }
}
