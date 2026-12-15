using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace FakeAgents;

/// <summary>
/// Claude Code double: <c>--version</c>, <c>auth status</c>, and <c>-p --input-format stream-json</c> sessions with
/// stream events, tool use, <c>can_use_tool</c> approvals, interrupt, structured output and auth errors (PoC-Claude).
/// Prompt directives: [slow], [tool], [approval:command], [auth-expired], [quota], [rate-limited]; fake-scenario.json adds scripted replies.
/// </summary>
internal static class FakeClaude
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Contains("--version"))
        {
            Console.WriteLine((FakeIo.Setting("version") ?? "2.1.346") + " (Claude Code)");
            return 0;
        }

        if (args.Length >= 2 && args[0] == "auth" && args[1] == "status")
        {
            var loggedIn = FakeIo.Flag("loggedIn", true);
            Console.WriteLine(new JsonObject
            {
                ["loggedIn"] = loggedIn,
                ["authMethod"] = loggedIn ? "claude.ai" : "none",
                ["apiProvider"] = "firstParty",
                ["subscriptionType"] = loggedIn ? "pro" : null,
                ["email"] = loggedIn ? "dev@example.com" : null,
            }.ToJsonString());
            return loggedIn ? 0 : 1;
        }

        if (!args.Contains("-p"))
        {
            Console.Error.WriteLine("fake claude: unsupported arguments");
            return 2;
        }

        await new Session(args).RunAsync().ConfigureAwait(false);
        return 0;
    }

    private sealed class Session(string[] args)
    {
        private readonly ChannelReader<JsonObject> _input = FakeIo.StartReader();
        private readonly Queue<JsonObject> _pending = new();
        private readonly string _sessionId = FakeIo.ArgValue(args, "--session-id") ?? FakeIo.ArgValue(args, "--resume") ?? Guid.NewGuid().ToString();
        private readonly string _model = FakeIo.ArgValue(args, "--model") ?? "sonnet";
        private bool _initSent;
        private int _permission;

        public async Task RunAsync()
        {
            while (true)
            {
                var msg = _pending.Count > 0 ? _pending.Dequeue() : await ReadAsync().ConfigureAwait(false);
                if (msg is null)
                {
                    return;
                }

                var type = msg["type"]?.GetValue<string>();
                if (type == "control_request")
                {
                    HandleControl(msg);
                }
                else if (type == "user")
                {
                    await TurnAsync(PromptOf(msg)).ConfigureAwait(false);
                }
            }
        }

        private async Task<JsonObject?> ReadAsync()
        {
            while (await _input.WaitToReadAsync().ConfigureAwait(false))
            {
                if (_input.TryRead(out var msg))
                {
                    return msg;
                }
            }

            return null;
        }

        private void HandleControl(JsonObject msg)
        {
            var id = msg["request_id"]?.GetValue<string>();
            var subtype = msg["request"]?["subtype"]?.GetValue<string>();
            JsonObject response = subtype == "initialize"
                ? new JsonObject
                {
                    ["models"] = new JsonArray(
                        new JsonObject { ["value"] = "sonnet", ["displayName"] = "Sonnet", ["resolvedModel"] = "claude-sonnet-5-5" },
                        new JsonObject { ["value"] = "opus", ["displayName"] = "Opus", ["resolvedModel"] = "claude-opus-5-5" }),
                    ["claude_code_version"] = FakeIo.Setting("version") ?? "2.1.346",
                }
                : [];
            FakeIo.Send(new JsonObject
            {
                ["type"] = "control_response",
                ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = id, ["response"] = response },
            });
        }

        private static string PromptOf(JsonObject msg)
        {
            var content = msg["message"]?["content"];
            if (content is JsonValue v)
            {
                return v.GetValue<string>();
            }

            return content is JsonArray parts
                ? string.Join("\n", parts.OfType<JsonObject>().Select(p => p["text"]?.GetValue<string>() ?? ""))
                : "";
        }

        private async Task TurnAsync(string prompt)
        {
            var system = FakeIo.ArgValue(args, "--append-system-prompt") ?? "";
            var scenario = FakeIo.Scenario(system + "\n" + prompt);
            if (FakeIo.Replay(scenario))
            {
                return;
            }

            if (!_initSent)
            {
                _initSent = true;
                FakeIo.Send(new JsonObject
                {
                    ["type"] = "system",
                    ["subtype"] = "init",
                    ["session_id"] = _sessionId,
                    ["model"] = _model,
                    ["cwd"] = Environment.CurrentDirectory,
                    ["apiKeySource"] = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is { Length: > 0 } ? "ANTHROPIC_API_KEY" : "none",
                    ["tools"] = new JsonArray(),
                    ["claude_code_version"] = FakeIo.Setting("version") ?? "2.1.346",
                });
            }

            if (prompt.Contains("[auth-expired]", StringComparison.Ordinal))
            {
                Result("success", true, "OAuth session expired and could not be refreshed", null);
                return;
            }

            // Quota report as in PoC-Claude F12; [rate-limited] = the 5h window is used up and the turn fails.
            // Also read from the system prompt, so a workflow step (whose brief carries the ticket text) can hit the limit.
            var limited = (system + prompt).Contains("[rate-limited]", StringComparison.Ordinal);
            if (limited || prompt.Contains("[quota]", StringComparison.Ordinal))
            {
                var resets = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
                FakeIo.Send(new JsonObject
                {
                    ["type"] = "rate_limit_event",
                    ["rate_limit_info"] = new JsonObject
                    {
                        ["status"] = limited ? "rejected" : "allowed",
                        ["resetsAt"] = resets,
                        ["rateLimitType"] = "five_hour",
                        ["isUsingOverage"] = false,
                        ["unifiedWindows"] = new JsonObject
                        {
                            ["five_hour"] = new JsonObject { ["utilization"] = limited ? 1.0 : 0.39, ["resetsAt"] = resets, ["status"] = limited ? "rejected" : "allowed" },
                            ["seven_day"] = new JsonObject { ["utilization"] = 0.31, ["resetsAt"] = resets + 86400, ["status"] = "allowed" },
                        },
                    },
                });
            }

            if (limited)
            {
                Result("success", true, "You've hit your usage limit · resets 5pm", null);
                return;
            }

            // Scenario "delayMs": think for a while before answering (interruptible), to observe running steps.
            if (scenario?["delayMs"] is JsonValue delay && delay.TryGetValue<int>(out var ms))
            {
                for (var waited = 0; waited < ms; waited += 100)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    if (InterruptRequested())
                    {
                        Result("error_during_execution", true, null, null);
                        return;
                    }
                }
            }

            var reply = scenario?["text"]?.GetValue<string>() ?? "Echo: " + (prompt.Length > 200 ? prompt[..200] : prompt);
            if (FakeIo.Directive(prompt, "approval") is { } command)
            {
                var allowed = await AskPermissionAsync(command).ConfigureAwait(false);
                if (allowed is null)
                {
                    return;
                }

                if (allowed.Value)
                {
                    ToolRoundTrip("Bash", new JsonObject { ["command"] = command }, "ok");
                }

                reply = allowed.Value ? "ran " + command : "denied " + command;
            }

            if (prompt.Contains("[tool]", StringComparison.Ordinal))
            {
                ToolRoundTrip("Read", new JsonObject { ["file_path"] = "README.md" }, "# readme");
            }

            FakeIo.WriteFiles(scenario);
            var slow = prompt.Contains("[slow]", StringComparison.Ordinal);
            var messageId = "msg_" + Guid.NewGuid().ToString("N")[..12];
            Stream(new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = messageId, ["model"] = _model } });
            Stream(new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } });
            var sent = new System.Text.StringBuilder();
            foreach (var chunk in FakeIo.Chunks(slow ? string.Concat(Enumerable.Repeat(reply + " ", 30)) : reply, slow ? 8 : 16))
            {
                if (slow)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    if (InterruptRequested())
                    {
                        Assistant(sent.ToString());
                        Result("error_during_execution", true, null, null);
                        return;
                    }
                }

                sent.Append(chunk);
                Stream(new JsonObject
                {
                    ["type"] = "content_block_delta",
                    ["index"] = 0,
                    ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = chunk },
                });
            }

            Stream(new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 });
            Stream(new JsonObject { ["type"] = "message_stop" });
            Assistant(sent.ToString());
            JsonNode? structured = null;
            if (FakeIo.ArgValue(args, "--json-schema") is not null)
            {
                structured = scenario?["structured"]?.DeepClone() ?? new JsonObject { ["ok"] = true };
            }

            Result("success", false, sent.ToString(), structured);
        }

        /// <summary>Drains stdin without blocking; an interrupt control request ends the turn, other messages wait (queued steering).</summary>
        private bool InterruptRequested()
        {
            while (_input.TryRead(out var msg))
            {
                if (msg["type"]?.GetValue<string>() == "control_request" && msg["request"]?["subtype"]?.GetValue<string>() == "interrupt")
                {
                    HandleControl(msg);
                    return true;
                }

                _pending.Enqueue(msg);
            }

            return false;
        }

        private async Task<bool?> AskPermissionAsync(string command)
        {
            var id = "perm-" + ++_permission;
            FakeIo.Send(new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = id,
                ["request"] = new JsonObject
                {
                    ["subtype"] = "can_use_tool",
                    ["tool_name"] = "Bash",
                    ["display_name"] = "Bash",
                    ["input"] = new JsonObject { ["command"] = command },
                    ["description"] = "Run " + command,
                    ["tool_use_id"] = "toolu_" + id,
                },
            });
            while (await ReadAsync().ConfigureAwait(false) is { } msg)
            {
                if (msg["type"]?.GetValue<string>() == "control_response" && msg["response"]?["request_id"]?.GetValue<string>() == id)
                {
                    return msg["response"]?["response"]?["behavior"]?.GetValue<string>() == "allow";
                }

                if (msg["type"]?.GetValue<string>() == "control_request" && msg["request"]?["subtype"]?.GetValue<string>() == "interrupt")
                {
                    HandleControl(msg);
                    Result("error_during_execution", true, null, null);
                    return null;
                }

                _pending.Enqueue(msg);
            }

            return null;
        }

        private void ToolRoundTrip(string tool, JsonObject input, string output)
        {
            var toolId = "toolu_" + Guid.NewGuid().ToString("N")[..10];
            FakeIo.Send(new JsonObject
            {
                ["type"] = "assistant",
                ["session_id"] = _sessionId,
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = toolId, ["name"] = tool, ["input"] = input }),
                },
            });
            FakeIo.Send(new JsonObject
            {
                ["type"] = "user",
                ["session_id"] = _sessionId,
                ["message"] = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = toolId, ["content"] = output }),
                },
            });
        }

        private void Stream(JsonObject evt) =>
            FakeIo.Send(new JsonObject { ["type"] = "stream_event", ["event"] = evt, ["session_id"] = _sessionId });

        private void Assistant(string text) =>
            FakeIo.Send(new JsonObject
            {
                ["type"] = "assistant",
                ["session_id"] = _sessionId,
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                },
            });

        private void Result(string subtype, bool isError, string? result, JsonNode? structured) =>
            FakeIo.Send(new JsonObject
            {
                ["type"] = "result",
                ["subtype"] = subtype,
                ["is_error"] = isError,
                ["result"] = result,
                ["session_id"] = _sessionId,
                ["num_turns"] = 1,
                ["duration_ms"] = 5,
                ["total_cost_usd"] = 0.001,
                ["usage"] = new JsonObject { ["input_tokens"] = 10, ["output_tokens"] = (result?.Length ?? 0) / 4 },
                ["structured_output"] = structured,
            });
    }
}
