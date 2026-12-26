using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace FakeAgents;

/// <summary>
/// Claude Code double: <c>--version</c>, <c>auth status</c>, and <c>-p --input-format stream-json</c> sessions with
/// stream events, tool use, <c>can_use_tool</c> approvals, interrupt, structured output and auth errors (PoC-Claude).
/// Prompt directives: [slow], [tool], [approval:command], [auth-expired], [quota], [rate-limited]; fake-scenario.json adds scripted replies
/// (<see cref="FakeIo.Scenario"/>).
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

        if (args is ["auth", "status"] or ["--setting-sources", "", "auth", "status"])
        {
            var loggedIn = FakeIo.Flag("loggedIn", true);
            Console.WriteLine(new JsonObject
            {
                ["loggedIn"] = loggedIn,
                ["authMethod"] = loggedIn ? FakeIo.Setting("authMethod") ?? "claude.ai" : "none",
                ["apiProvider"] = "firstParty",
                ["subscriptionType"] = loggedIn ? "pro" : null,
                ["email"] = loggedIn ? "dev@example.com" : null,
            }.ToJsonString());
            return loggedIn ? 0 : 1;
        }

        if (!args.Contains("-p"))
        {
            return await FakeTerminal.RunAsync("claude", args).ConfigureAwait(false);
        }

        return await new Session(args).RunAsync().ConfigureAwait(false);
    }

    private sealed class Session(string[] args)
    {
        private readonly ChannelReader<JsonObject> _input = FakeIo.StartReader();
        private readonly Queue<JsonObject> _pending = new();
        private readonly string _sessionId = FakeIo.ArgValue(args, "--session-id") ?? FakeIo.ArgValue(args, "--resume") ?? Guid.NewGuid().ToString();
        private readonly string _model = FakeIo.ArgValue(args, "--model") ?? "sonnet";
        private readonly bool _allowBypass = args.Contains("--allow-dangerously-skip-permissions");
        private readonly HashSet<string> _disallowedTools = ParseDisallowed(args);
        private string _permissionMode = FakeIo.ArgValue(args, "--permission-mode") ?? "manual";
        private bool _initSent;
        private int _permission;
        private int _exitCode;
        private int? _contextWindow;

        private static HashSet<string> ParseDisallowed(string[] args)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (FakeIo.ArgValue(args, "--disallowedTools") is { } list)
            {
                foreach (var rule in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    set.Add(rule);
                }
            }

            if (FakeIo.ArgValue(args, "--settings") is { } settingsPath && File.Exists(settingsPath))
            {
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(settingsPath));
                    if (node?["permissions"]?["deny"] is JsonArray deny)
                    {
                        foreach (var item in deny)
                        {
                            if (item?.GetValue<string>() is { Length: > 0 } rule)
                            {
                                set.Add(rule);
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore malformed settings in fake double.
                }
            }

            return set;
        }

        private bool IsLayer1Denied(string toolName, string target)
        {
            if (string.Equals(toolName, "Bash", StringComparison.OrdinalIgnoreCase))
            {
                var normalized = target.Trim();
                foreach (var rule in _disallowedTools)
                {
                    if (!rule.StartsWith("Bash(", StringComparison.OrdinalIgnoreCase) || !rule.EndsWith(')'))
                    {
                        continue;
                    }

                    var inner = rule[5..^1];
                    if (inner.EndsWith(" *", StringComparison.Ordinal))
                    {
                        var prefix = inner[..^2];
                        if (normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                            || normalized.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                    else if (normalized.Equals(inner, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }

            var path = target.Replace('\\', '/');
            if ((path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || path.Contains("/.git/", StringComparison.OrdinalIgnoreCase))
                && (_disallowedTools.Contains("Edit(.git/**)") || _disallowedTools.Contains("Write(.git/**)")))
            {
                return true;
            }

            return false;
        }

        public async Task<int> RunAsync()
        {
            // As recorded from Claude Code 2.1.346: a missing --resume target is reported at once, before any input is read.
            if (FakeIo.ArgValue(args, "--resume") is { } lost && FakeIo.Setting("conversations") == "lost")
            {
                var message = "No conversation found with session ID: " + lost;
                FakeIo.Send(new JsonObject
                {
                    ["type"] = "result",
                    ["subtype"] = "error_during_execution",
                    ["is_error"] = true,
                    ["num_turns"] = 0,
                    ["session_id"] = lost,
                    ["errors"] = new JsonArray(message),
                    ["startup_failure_reason"] = "resume_target_not_found",
                });
                await Console.Error.WriteLineAsync(message).ConfigureAwait(false);
                return 1;
            }

            while (true)
            {
                var msg = _pending.Count > 0 ? _pending.Dequeue() : await ReadAsync().ConfigureAwait(false);
                if (msg is null)
                {
                    return _exitCode;
                }

                var type = msg["type"]?.GetValue<string>();
                if (type == "control_request")
                {
                    HandleControl(msg);
                }
                else if (type == "user")
                {
                    await TurnAsync(PromptOf(msg)).ConfigureAwait(false);
                    if (_exitCode != 0)
                    {
                        return _exitCode;
                    }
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
            if (subtype == "set_permission_mode")
            {
                var requested = msg["request"]?["mode"]?.GetValue<string>() ?? "manual";
                FakeIo.LogEvent("claude-set-permission-mode", new JsonObject
                {
                    ["mode"] = requested,
                    ["allowBypass"] = _allowBypass,
                });
                if (FakeIo.Flag("rejectPermissionMode", false) || (requested == "bypassPermissions" && !_allowBypass))
                {
                    FakeIo.Send(new JsonObject
                    {
                        ["type"] = "control_response",
                        ["response"] = new JsonObject
                        {
                            ["subtype"] = "error",
                            ["request_id"] = id,
                            ["error"] = FakeIo.Flag("rejectPermissionMode", false) ? "permission_mode_rejected" : "bypass_not_launched",
                        },
                    });
                    return;
                }

                _permissionMode = requested;
                var reported = requested == "manual" ? "default" : requested;
                FakeIo.Send(new JsonObject
                {
                    ["type"] = "control_response",
                    ["response"] = new JsonObject
                    {
                        ["subtype"] = "success",
                        ["request_id"] = id,
                        ["response"] = new JsonObject
                        {
                            ["mode"] = reported,
                        },
                    },
                });
                FakeIo.Send(new JsonObject
                {
                    ["type"] = "system",
                    ["subtype"] = "status",
                    ["permissionMode"] = reported,
                });
                return;
            }

            JsonObject response = subtype == "initialize"
                ? new JsonObject
                {
                    ["models"] = new JsonArray(
                        new JsonObject { ["value"] = "sonnet", ["displayName"] = "Sonnet", ["resolvedModel"] = "claude-sonnet-5-6" },
                        new JsonObject { ["value"] = "opus", ["displayName"] = "Opus", ["resolvedModel"] = "claude-opus-5-6" }),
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
            if (scenario?["stderr"] is JsonValue stderrVal && stderrVal.TryGetValue<string>(out var stderrText))
            {
                Console.Error.WriteLine(stderrText);
                Console.Error.Flush();
            }

            if (scenario?["exitCode"] is JsonValue exitVal && exitVal.TryGetValue<int>(out var exitCode) && exitCode != 0)
            {
                _exitCode = exitCode;
                return;
            }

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

            // A gateway that refuses its token: the real CLI repeats the request and says so in api_retry events, then waits.
            if (Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN") is { Length: > 0 } && FakeIo.Flag("refuseToken", false))
            {
                for (var attempt = 1; attempt <= 2; attempt++)
                {
                    FakeIo.Send(new JsonObject
                    {
                        ["type"] = "system",
                        ["subtype"] = "api_retry",
                        ["attempt"] = attempt,
                        ["max_retries"] = 10,
                        ["retry_delay_ms"] = 540.25,
                        ["error_status"] = 401,
                        ["error"] = "authentication_failed",
                    });
                }

                await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
            }

            if (prompt.Contains("[auth-expired]", StringComparison.Ordinal) || FakeIo.Fails(scenario, "auth"))
            {
                Result("success", true, "OAuth session expired and could not be refreshed", null);
                return;
            }

            // Quota report as in PoC-Claude F12; [rate-limited] = the 5h window is used up and the turn fails.
            // Also read from the system prompt, so a workflow step (whose brief carries the ticket text) can hit the limit.
            var limited = (system + prompt).Contains("[rate-limited]", StringComparison.Ordinal) || FakeIo.Fails(scenario, "rateLimited");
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

            // Think for a while before answering (interruptible), to observe running steps.
            for (var waited = 0; FakeIo.Holds(scenario, waited); waited += 100)
            {
                await Task.Delay(100).ConfigureAwait(false);
                if (InterruptRequested())
                {
                    Result("error_during_execution", true, null, null);
                    return;
                }
            }

            if (scenario?["slowEdit"] is JsonObject slowEdit)
            {
                await SlowEditAsync(slowEdit).ConfigureAwait(false);
            }

            if (scenario?["mcp"] is JsonArray mcpCalls)
            {
                await FakeMcp.CallAllAsync(mcpCalls, args).ConfigureAwait(false);
            }

            var reply = scenario?["text"]?.GetValue<string>() ?? "Echo: " + (prompt.Length > 200 ? prompt[..200] : prompt);
            if (prompt.Contains("[mode-check]", StringComparison.Ordinal))
            {
                reply = "mode=" + _permissionMode;
            }

            if (FakeIo.Directive(prompt, "edit") is { } editPath)
            {
                if (IsLayer1Denied("Edit", editPath))
                {
                    ToolRoundTrip("Edit", new JsonObject { ["file_path"] = editPath }, "Permission to use Edit has been denied.", isError: true);
                    reply = "cli-denied edit " + editPath;
                }
                else
                {
                    var full = Path.GetFullPath(Path.IsPathRooted(editPath) ? editPath : Path.Combine(Environment.CurrentDirectory, editPath));
                    var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.CurrentDirectory));
                    var inside = full.Equals(root, StringComparison.OrdinalIgnoreCase)
                                 || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    bool? allowed;
                    if (_permissionMode == "bypassPermissions" || (_permissionMode == "acceptEdits" && inside))
                    {
                        allowed = true;
                    }
                    else
                    {
                        allowed = await AskToolPermissionAsync("Edit", new JsonObject { ["file_path"] = editPath }, "Edit " + editPath).ConfigureAwait(false);
                        if (allowed is null)
                        {
                            return;
                        }
                    }

                    if (allowed.Value)
                    {
                        if (inside)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                            File.WriteAllText(full, "edited\n");
                        }

                        ToolRoundTrip("Edit", new JsonObject { ["file_path"] = editPath }, "ok");
                    }

                    reply = allowed.Value ? "edited " + editPath : "denied edit " + editPath;
                }
            }

            if (FakeIo.Directive(prompt, "approval") is { } command)
            {
                if (_permissionMode == "bypassPermissions")
                {
                    if (IsLayer1Denied("Bash", command))
                    {
                        ToolRoundTrip("Bash", new JsonObject { ["command"] = command }, $"Permission to use Bash with command {command} has been denied.", isError: true);
                        reply = "cli-denied " + command;
                    }
                    else
                    {
                        ToolRoundTrip("Bash", new JsonObject { ["command"] = command }, "ok");
                        reply = "ran " + command;
                    }
                }
                else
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
            }

            if (prompt.Contains("[tool]", StringComparison.Ordinal))
            {
                ToolRoundTrip("Read", new JsonObject { ["file_path"] = "README.md" }, "# readme");
            }

            foreach (var tool in scenario?["tools"]?.AsArray() ?? [])
            {
                await Task.Delay(400).ConfigureAwait(false);
                ToolRoundTrip(tool!["name"]!.GetValue<string>(), tool["input"]!.DeepClone().AsObject(), tool["result"]?.GetValue<string>() ?? "ok");
            }

            FakeIo.WriteFiles(scenario);
            if (FakeIo.Fails(scenario, "error"))
            {
                Result("success", true, "The scripted turn failed.", null);
                return;
            }

            var slow = prompt.Contains("[slow]", StringComparison.Ordinal);
            var streamDelayMs = scenario?["streamDelayMs"] is JsonValue sdv && sdv.TryGetValue<int>(out var sd) ? sd : 0;
            var streamChunkSize = scenario?["streamChunkSize"] is JsonValue scv && scv.TryGetValue<int>(out var sc) && sc > 0 ? sc : (slow ? 8 : 16);
            var afterStreamDelayMs = scenario?["afterStreamDelayMs"] is JsonValue asv && asv.TryGetValue<int>(out var asd) ? asd : 0;
            var messageId = "msg_" + Guid.NewGuid().ToString("N")[..12];
            var start = new JsonObject { ["id"] = messageId, ["model"] = _model };
            if (scenario?["contextTokens"]?.GetValue<int>() is { } contextTokens)
            {
                // As the CLI does: each request reports its own size, the result adds them up.
                start["usage"] = new JsonObject { ["input_tokens"] = 10, ["cache_read_input_tokens"] = contextTokens - 10, ["output_tokens"] = 1 };
                _contextWindow = 1_000_000;
            }

            Stream(new JsonObject { ["type"] = "message_start", ["message"] = start });
            if (scenario?["thinking"]?.GetValue<string>() is { } thinking)
            {
                Stream(new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "thinking", ["thinking"] = "" } });
                foreach (var chunk in FakeIo.Chunks(thinking, streamChunkSize))
                {
                    await Task.Delay(streamDelayMs).ConfigureAwait(false);
                    Stream(new JsonObject
                    {
                        ["type"] = "content_block_delta",
                        ["index"] = 0,
                        ["delta"] = new JsonObject { ["type"] = "thinking_delta", ["thinking"] = chunk },
                    });
                }

                Stream(new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 });
            }

            Stream(new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } });
            var sent = new System.Text.StringBuilder();
            foreach (var chunk in FakeIo.Chunks(slow ? string.Concat(Enumerable.Repeat(reply + " ", 30)) : reply, streamChunkSize))
            {
                if (slow || streamDelayMs > 0)
                {
                    await Task.Delay(streamDelayMs > 0 ? streamDelayMs : 100).ConfigureAwait(false);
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

            if (afterStreamDelayMs > 0)
            {
                for (var waited = 0; waited < afterStreamDelayMs; waited += 100)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    if (InterruptRequested())
                    {
                        Assistant(sent.ToString());
                        Result("error_during_execution", true, null, null);
                        return;
                    }
                }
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

        /// <summary>
        /// Writes "path" in two halves, "first" and "second", and waits for the release of "between" in the middle. "background" then leaves a
        /// program running until that name is released. The turn ends when "end" is released.
        /// </summary>
        private async Task SlowEditAsync(JsonObject edit)
        {
            static Task WaitAsync(JsonObject edit, string key) => edit[key] is null
                ? Task.CompletedTask
                : Task.Run(async () =>
                {
                    while (FakeIo.Holds(new JsonObject { ["waitFor"] = edit[key]!.GetValue<string>() }, 0))
                    {
                        await Task.Delay(50).ConfigureAwait(false);
                    }
                });

            var path = edit["path"]!.GetValue<string>();
            var id = "tool-slow";
            FakeIo.Send(new JsonObject
            {
                ["type"] = "assistant",
                ["message"] = new JsonObject
                {
                    ["id"] = "msg-slow",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = id,
                        ["name"] = "Edit",
                        ["input"] = new JsonObject { ["file_path"] = path },
                    }),
                },
            });
            await File.WriteAllTextAsync(path, edit["first"]!.GetValue<string>()).ConfigureAwait(false);
            await WaitAsync(edit, "between").ConfigureAwait(false);
            await File.AppendAllTextAsync(path, edit["second"]!.GetValue<string>()).ConfigureAwait(false);
            using var child = edit["background"] is null ? null : System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--sleep-child")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            FakeIo.Send(new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = id,
                        ["content"] = "ok",
                    }),
                },
            });
            if (child is not null)
            {
                await WaitAsync(edit, "background").ConfigureAwait(false);
                child.Kill();
            }

            await WaitAsync(edit, "end").ConfigureAwait(false);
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

        private Task<bool?> AskPermissionAsync(string command) =>
            AskToolPermissionAsync("Bash", new JsonObject { ["command"] = command }, "Run " + command);

        private async Task<bool?> AskToolPermissionAsync(string toolName, JsonObject input, string description)
        {
            var id = "perm-" + ++_permission;
            FakeIo.Send(new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = id,
                ["request"] = new JsonObject
                {
                    ["subtype"] = "can_use_tool",
                    ["tool_name"] = toolName,
                    ["display_name"] = toolName,
                    ["input"] = input,
                    ["description"] = description,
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

        private void ToolRoundTrip(string tool, JsonObject input, string output, bool isError = false)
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
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = toolId,
                        ["content"] = output,
                        ["is_error"] = isError,
                    }),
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
                ["modelUsage"] = _contextWindow is null ? null : new JsonObject { [_model] = new JsonObject { ["contextWindow"] = _contextWindow } },
                ["structured_output"] = structured,
            });
    }
}
