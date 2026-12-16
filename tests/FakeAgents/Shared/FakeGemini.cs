using System.Text.Json.Nodes;

namespace FakeAgents;

/// <summary>
/// Gemini CLI double: <c>--version</c>, <c>--help</c>, and headless <c>--prompt --output-format stream-json --approval-mode plan</c>.
/// Prompt directives: [slow], [tool], [approval:command], [write:path], [auth-expired], [quota], [rate-limited].
/// </summary>
internal static class FakeGemini
{
    private const string DefaultHelp = """
        Usage: gemini [options]
          --prompt <text>                      Run non-interactively
          --output-format <text|json|stream-json>
          --approval-mode <default|auto_edit|yolo|plan>  plan (read-only)
          --resume <session-id>                Resume a previous session
          --allowed-mcp-server-names <names>   Restrict MCP servers
          --model <model>                      Model name
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Contains("--version"))
        {
            Console.WriteLine(FakeIo.Setting("version") ?? "0.73.0");
            return 0;
        }

        if (args.Contains("--help"))
        {
            Console.WriteLine(FakeIo.Setting("help") ?? DefaultHelp);
            return 0;
        }

        var prompt = FakeIo.ArgValue(args, "--prompt");
        if (prompt is null || FakeIo.ArgValue(args, "--output-format") != "stream-json")
        {
            Console.Error.WriteLine("fake gemini: unsupported arguments");
            return 2;
        }

        var sessionId = FakeIo.ArgValue(args, "--resume") ?? "gem_" + Guid.NewGuid().ToString("N")[..12];
        var model = FakeIo.ArgValue(args, "--model") ?? "gemini-2.5-pro";
        var systemPath = Environment.GetEnvironmentVariable("GEMINI_SYSTEM_MD");
        var systemPrompt = systemPath is not null && File.Exists(systemPath) ? File.ReadAllText(systemPath) : string.Empty;
        var scenario = FakeIo.Scenario(systemPrompt + "\n" + prompt);
        if (FakeIo.Replay(scenario))
        {
            return 0;
        }

        FakeIo.Send(new JsonObject
        {
            ["type"] = "init",
            ["session_id"] = sessionId,
            ["model"] = model,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

        if (prompt.Contains("[auth-expired]", StringComparison.Ordinal))
        {
            FakeIo.Send(new JsonObject
            {
                ["type"] = "result",
                ["status"] = "error",
                ["error"] = new JsonObject
                {
                    ["type"] = "UNAUTHENTICATED",
                    ["message"] = "OAuth credentials expired. Please login again.",
                },
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            });
            return 41;
        }

        if ((systemPrompt + prompt).Contains("[rate-limited]", StringComparison.Ordinal))
        {
            FakeIo.Send(new JsonObject
            {
                ["type"] = "result",
                ["status"] = "error",
                ["error"] = new JsonObject
                {
                    ["type"] = "RESOURCE_EXHAUSTED",
                    ["message"] = "429 RESOURCE_EXHAUSTED: Quota exceeded for Gemini CLI.",
                },
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            });
            return 42;
        }

        if (prompt.Contains("[quota]", StringComparison.Ordinal))
        {
            FakeIo.Send(new JsonObject
            {
                ["type"] = "error",
                ["severity"] = "warning",
                ["message"] = "Approaching subscription usage quota.",
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            });
        }

        if (scenario?["delayMs"] is JsonValue delay && delay.TryGetValue<int>(out var ms))
        {
            await Task.Delay(ms).ConfigureAwait(false);
        }

        var readOnly = IsReadOnly(args);
        var reply = scenario?["text"]?.GetValue<string>() ?? "Echo: " + (prompt.Length > 200 ? prompt[..200] : prompt);

        if (FakeIo.Directive(prompt, "approval") is { } command)
        {
            var toolId = "tool_" + Guid.NewGuid().ToString("N")[..8];
            FakeIo.Send(new JsonObject
            {
                ["type"] = "tool_use",
                ["tool_id"] = toolId,
                ["tool_name"] = "run_shell_command",
                ["parameters"] = new JsonObject
                {
                    ["command"] = command,
                },
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            });
            FakeIo.Send(new JsonObject
            {
                ["type"] = "tool_result",
                ["tool_id"] = toolId,
                ["status"] = "error",
                ["output"] = "Tool execution denied in read-only plan mode.",
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            });
            reply = "denied " + command;
        }

        var targetPath = FakeIo.Directive(prompt, "write");
        if (targetPath is not null || scenario?["writeFiles"] is JsonObject)
        {
            var path = targetPath ?? (scenario?["writeFiles"] as JsonObject)?.Select(p => p.Key).FirstOrDefault() ?? "blocked.txt";
            if (readOnly)
            {
                var toolId = "tool_" + Guid.NewGuid().ToString("N")[..8];
                FakeIo.Send(new JsonObject
                {
                    ["type"] = "tool_use",
                    ["tool_id"] = toolId,
                    ["tool_name"] = "write_file",
                    ["parameters"] = new JsonObject
                    {
                        ["file_path"] = path,
                    },
                    ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
                });
                FakeIo.Send(new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_id"] = toolId,
                    ["status"] = "error",
                    ["output"] = "Write tools are disabled in read-only plan mode.",
                    ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
                });
                reply = "read-only refused write to " + path;
            }
            else
            {
                FakeIo.WriteFiles(scenario);
            }
        }

        if (prompt.Contains("[tool]", StringComparison.Ordinal))
        {
            var toolId = "tool_" + Guid.NewGuid().ToString("N")[..8];
            FakeIo.Send(new JsonObject
            {
                ["type"] = "tool_use",
                ["tool_id"] = toolId,
                ["tool_name"] = "read_file",
                ["parameters"] = new JsonObject
                {
                    ["file_path"] = "README.md",
                },
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            });
            FakeIo.Send(new JsonObject
            {
                ["type"] = "tool_result",
                ["tool_id"] = toolId,
                ["status"] = "success",
                ["output"] = "# readme",
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            });
        }

        var slow = prompt.Contains("[slow]", StringComparison.Ordinal);
        var payload = slow ? string.Concat(Enumerable.Repeat(reply + " ", 30)) : reply;
        foreach (var chunk in FakeIo.Chunks(payload, slow ? 8 : 16))
        {
            if (slow)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }

            FakeIo.Send(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "assistant",
                ["content"] = chunk,
                ["delta"] = true,
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            });
        }

        FakeIo.Send(new JsonObject
        {
            ["type"] = "result",
            ["status"] = "success",
            ["stats"] = new JsonObject
            {
                ["total_tokens"] = 100 + payload.Length / 4,
                ["input_tokens"] = 100,
                ["output_tokens"] = payload.Length / 4,
                ["duration_ms"] = 12,
            },
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });
        return 0;
    }

    private static bool IsReadOnly(string[] args)
    {
        if (FakeIo.ArgValue(args, "--approval-mode") == "plan")
        {
            return true;
        }

        var settingsPath = Environment.GetEnvironmentVariable("GEMINI_CLI_SYSTEM_SETTINGS_PATH");
        if (settingsPath is null || !File.Exists(settingsPath))
        {
            return false;
        }

        var excluded = JsonNode.Parse(File.ReadAllText(settingsPath))?["tools"]?["exclude"] as JsonArray;
        return excluded?.Any(n => string.Equals(n?.GetValue<string>(), "write_file", StringComparison.Ordinal)) == true;
    }
}
