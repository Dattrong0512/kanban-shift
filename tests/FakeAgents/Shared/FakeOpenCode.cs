using System.Text.Json.Nodes;

namespace FakeAgents;

/// <summary>
/// OpenCode double: <c>--version</c>, <c>run --help</c>, and headless <c>opencode run --format json --agent ... --pure</c>.
/// Prompt directives: [slow], [tool], [approval:command], [write:path], [auth-expired], [quota], [rate-limited].
/// </summary>
internal static class FakeOpenCode
{
    private const string DefaultHelp = """
        Usage: opencode run [options] [prompt]
          --format <default|json>   Output format
          --agent <name>            Agent profile to use
          --session <id>            Continue an existing session
          --model <provider/model>  Model override
          --pure                    Run without external plugins
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Contains("--version"))
        {
            Console.WriteLine(FakeIo.Setting("version") ?? "1.19.6");
            return 0;
        }

        if (args.Length >= 2 && args[0] == "run" && args.Contains("--help"))
        {
            Console.WriteLine(FakeIo.Setting("help") ?? DefaultHelp);
            return 0;
        }

        if (args.Length < 2 || args[0] != "run" || FakeIo.ArgValue(args, "--format") != "json")
        {
            Console.Error.WriteLine("fake opencode: unsupported arguments");
            return 2;
        }

        var prompt = ExtractPrompt(args);
        if (prompt is null)
        {
            Console.Error.WriteLine("fake opencode: missing prompt");
            return 2;
        }

        var sessionId = FakeIo.ArgValue(args, "--session") ?? "ses_" + Guid.NewGuid().ToString("N")[..12];
        var config = ReadConfig();
        var agentName = FakeIo.ArgValue(args, "--agent") ?? config?["default_agent"]?.GetValue<string>();
        var systemPrompt = agentName is not null ? config?["agent"]?[agentName]?["prompt"]?.GetValue<string>() ?? string.Empty : string.Empty;
        var scenario = FakeIo.Scenario(systemPrompt + "\n" + prompt);
        if (FakeIo.Replay(scenario))
        {
            return 0;
        }

        FakeIo.Send(new JsonObject
        {
            ["type"] = "step_start",
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["sessionID"] = sessionId,
            ["part"] = new JsonObject
            {
                ["id"] = "prt_" + Guid.NewGuid().ToString("N")[..8],
                ["sessionID"] = sessionId,
                ["type"] = "step-start",
            },
        });

        if (prompt.Contains("[auth-expired]", StringComparison.Ordinal))
        {
            FakeIo.Send(new JsonObject
            {
                ["type"] = "error",
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["sessionID"] = sessionId,
                ["error"] = new JsonObject
                {
                    ["name"] = "ProviderAuthError",
                    ["data"] = new JsonObject
                    {
                        ["message"] = "401 Unauthorized: authentication failed",
                        ["statusCode"] = 401,
                    },
                },
            });
            return 1;
        }

        if ((systemPrompt + prompt).Contains("[rate-limited]", StringComparison.Ordinal))
        {
            FakeIo.Send(new JsonObject
            {
                ["type"] = "error",
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["sessionID"] = sessionId,
                ["error"] = new JsonObject
                {
                    ["name"] = "APIError",
                    ["data"] = new JsonObject
                    {
                        ["message"] = "Rate limit exceeded (429 Too Many Requests)",
                        ["statusCode"] = 429,
                        ["isRetryable"] = true,
                    },
                },
            });
            return 1;
        }

        if (scenario?["delayMs"] is JsonValue delay && delay.TryGetValue<int>(out var ms))
        {
            await Task.Delay(ms).ConfigureAwait(false);
        }

        var readOnly = IsReadOnly(config, agentName);
        var reply = scenario?["text"]?.GetValue<string>() ?? "Echo: " + (prompt.Length > 200 ? prompt[..200] : prompt);

        if (FakeIo.Directive(prompt, "approval") is { } command)
        {
            EmitTool(sessionId, "bash", new JsonObject { ["command"] = command }, "error", null,
                "Permission denied: bash is set to deny in read-only mode.");
            reply = "denied " + command;
        }

        var targetPath = FakeIo.Directive(prompt, "write");
        if (targetPath is not null || scenario?["writeFiles"] is JsonObject)
        {
            var path = targetPath ?? (scenario?["writeFiles"] as JsonObject)?.Select(p => p.Key).FirstOrDefault() ?? "blocked.txt";
            if (readOnly)
            {
                EmitTool(sessionId, "edit", new JsonObject { ["filePath"] = path }, "error", null,
                    "Permission denied: edit is set to deny.");
                reply = "read-only refused write to " + path;
            }
            else
            {
                FakeIo.WriteFiles(scenario);
            }
        }

        if (prompt.Contains("[tool]", StringComparison.Ordinal))
        {
            EmitTool(sessionId, "read", new JsonObject { ["filePath"] = "README.md" }, "completed", "# readme", null);
        }

        var slow = prompt.Contains("[slow]", StringComparison.Ordinal);
        var payload = slow ? string.Concat(Enumerable.Repeat(reply + " ", 30)) : reply;
        var messageId = "msg_" + Guid.NewGuid().ToString("N")[..10];
        foreach (var chunk in FakeIo.Chunks(payload, slow ? 8 : 16))
        {
            if (slow)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }

            FakeIo.Send(new JsonObject
            {
                ["type"] = "text",
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["sessionID"] = sessionId,
                ["part"] = new JsonObject
                {
                    ["id"] = "prt_" + Guid.NewGuid().ToString("N")[..8],
                    ["sessionID"] = sessionId,
                    ["messageID"] = messageId,
                    ["type"] = "text",
                    ["text"] = chunk,
                },
            });
        }

        var quotaTokens = prompt.Contains("[quota]", StringComparison.Ordinal) ? 250 : 100;
        FakeIo.Send(new JsonObject
        {
            ["type"] = "step_finish",
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["sessionID"] = sessionId,
            ["part"] = new JsonObject
            {
                ["id"] = "prt_" + Guid.NewGuid().ToString("N")[..8],
                ["sessionID"] = sessionId,
                ["messageID"] = messageId,
                ["type"] = "step-finish",
                ["reason"] = "stop",
                ["cost"] = 0.001,
                ["tokens"] = new JsonObject
                {
                    ["input"] = quotaTokens,
                    ["output"] = payload.Length / 4,
                    ["reasoning"] = 0,
                },
            },
        });
        return 0;
    }

    private static void EmitTool(string sessionId, string tool, JsonObject input, string status, string? output, string? error)
    {
        var state = new JsonObject
        {
            ["status"] = status,
            ["input"] = input,
        };
        if (output is not null)
        {
            state["output"] = output;
        }

        if (error is not null)
        {
            state["error"] = error;
        }

        FakeIo.Send(new JsonObject
        {
            ["type"] = "tool_use",
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["sessionID"] = sessionId,
            ["part"] = new JsonObject
            {
                ["id"] = "prt_" + Guid.NewGuid().ToString("N")[..8],
                ["sessionID"] = sessionId,
                ["callID"] = "call_" + Guid.NewGuid().ToString("N")[..8],
                ["type"] = "tool",
                ["tool"] = tool,
                ["state"] = state,
            },
        });
    }

    private static string? ExtractPrompt(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                return i + 1 < args.Length ? args[i + 1] : null;
            }

            if (arg is "--format" or "--agent" or "--session" or "--model")
            {
                i++;
                continue;
            }

            if (arg.StartsWith('-'))
            {
                continue;
            }

            return arg;
        }

        return null;
    }

    private static JsonObject? ReadConfig()
    {
        var path = Environment.GetEnvironmentVariable("OPENCODE_CONFIG");
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
    }

    private static bool IsReadOnly(JsonObject? config, string? agentName)
    {
        if (config is null)
        {
            return false;
        }

        var topEdit = config["permission"]?["edit"]?.GetValue<string>();
        var agentEdit = agentName is not null ? config["agent"]?[agentName]?["permission"]?["edit"]?.GetValue<string>() : null;
        return string.Equals(topEdit, "deny", StringComparison.OrdinalIgnoreCase)
               || string.Equals(agentEdit, "deny", StringComparison.OrdinalIgnoreCase);
    }
}
