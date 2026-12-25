using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace FakeAgents;

/// <summary>
/// Codex double: <c>--version</c> and <c>app-server</c> JSON-RPC (initialize, account/read, model/list,
/// windowsSandbox/readiness, thread/start|resume, turn/start|steer|interrupt, command approvals) as in PoC-Codex.
/// </summary>
internal static class FakeCodex
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Contains("--version"))
        {
            Console.WriteLine("codex-cli " + (FakeIo.Setting("version") ?? "0.175.0"));
            return 0;
        }

        if (args.Length == 0 || args[0] != "app-server")
        {
            return await FakeTerminal.RunAsync("codex", args).ConfigureAwait(false);
        }

        await new Server().RunAsync().ConfigureAwait(false);
        return 0;
    }

    private sealed class Server
    {
        private readonly ChannelReader<JsonObject> _input = FakeIo.StartReader();
        private readonly Queue<JsonObject> _pending = new();
        private string? _threadId;
        private string? _developerInstructions;
        private string _approvalPolicy = "untrusted";
        private string _approvalsReviewer = "user";
        private string _sandbox = "read-only";
        private int _serverRequest;

        public async Task RunAsync()
        {
            while (true)
            {
                var msg = _pending.Count > 0 ? _pending.Dequeue() : await ReadAsync().ConfigureAwait(false);
                if (msg is null)
                {
                    return;
                }

                var method = msg["method"]?.GetValue<string>();
                var id = msg["id"]?.DeepClone();
                if (method is null || id is null)
                {
                    continue;
                }

                await HandleAsync(method, id, msg["params"] as JsonObject).ConfigureAwait(false);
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

        private async Task HandleAsync(string method, JsonNode id, JsonObject? p)
        {
            if (string.Equals(FakeIo.Setting("hangMethod"), method, StringComparison.Ordinal))
            {
                return;
            }

            switch (method)
            {
                case "initialize":
                    Reply(id, new JsonObject { ["userAgent"] = "fake-codex/0.175.0", ["codexHome"] = Environment.GetEnvironmentVariable("CODEX_HOME") });
                    break;
                case "account/read" when FakeIo.Setting("accountError") is { } accountError:
                    FakeIo.Send(new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["code"] = -32603, ["message"] = accountError } });
                    break;
                case "account/read":
                    Reply(id, FakeIo.Flag("loggedIn", true)
                        ? new JsonObject { ["account"] = new JsonObject { ["type"] = "chatgpt", ["email"] = "dev@example.com", ["planType"] = "plus" } }
                        : new JsonObject { ["account"] = null, ["requiresOpenaiAuth"] = true });
                    break;
                case "model/list":
                    {
                        var customModels = FakeIo.Setting("modelsJson");
                        var data = customModels is not null && JsonNode.Parse(customModels) is JsonArray customArray
                            ? customArray
                            : new JsonArray(
                                new JsonObject { ["id"] = "gpt-6.2-sol", ["displayName"] = "GPT-6.2 Sol", ["isDefault"] = true },
                                new JsonObject { ["id"] = "gpt-6.2-mini", ["displayName"] = "GPT-6.2 Mini", ["isDefault"] = false });
                        Reply(id, new JsonObject
                        {
                            ["data"] = data,
                        });
                        break;
                    }
                case "windowsSandbox/readiness":
                    Reply(id, new JsonObject { ["status"] = FakeIo.Setting("sandbox") ?? "ready" });
                    break;
                case "account/rateLimits/read":
                    Reply(id, new JsonObject { ["rateLimits"] = new JsonObject { ["primary"] = new JsonObject { ["usedPercent"] = 12, ["windowDurationMins"] = 300 } } });
                    break;
                case "thread/start":
                case "thread/resume":
                    if (method == "thread/resume" && FakeIo.Setting("conversations") == "lost")
                    {
                        FakeIo.Send(new JsonObject
                        {
                            ["id"] = id,
                            ["error"] = new JsonObject { ["code"] = -32600, ["message"] = "no rollout found for thread id " + p?["threadId"] },
                        });
                        break;
                    }

                    _threadId = p?["threadId"]?.GetValue<string>() ?? Guid.NewGuid().ToString();
                    _developerInstructions = p?["developerInstructions"]?.GetValue<string>();
                    _approvalPolicy = p?["approvalPolicy"]?.GetValue<string>() ?? _approvalPolicy;
                    _approvalsReviewer = p?["approvalsReviewer"]?.GetValue<string>() ?? "";
                    _sandbox = p?["sandbox"]?.GetValue<string>() ?? _sandbox;
                    FakeIo.LogEvent("codex-" + method, new JsonObject
                    {
                        ["approvalPolicy"] = _approvalPolicy,
                        ["approvalsReviewer"] = _approvalsReviewer,
                        ["sandbox"] = _sandbox,
                        ["threadId"] = _threadId,
                        ["developerInstructions"] = _developerInstructions,
                        ["autoCompactTokenLimit"] = p?["config"]?["model_auto_compact_token_limit"]?.DeepClone(),
                    });
                    Reply(id, new JsonObject
                    {
                        ["thread"] = new JsonObject { ["id"] = _threadId },
                        ["model"] = p?["model"]?.GetValue<string>(),
                        ["sandbox"] = new JsonObject { ["type"] = _sandbox },
                    });
                    break;
                case "turn/start":
                    await TurnAsync(id, p).ConfigureAwait(false);
                    break;
                default:
                    FakeIo.Send(new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "unknown method " + method } });
                    break;
            }
        }

        private async Task TurnAsync(JsonNode id, JsonObject? p)
        {
            if (p?["approvalPolicy"]?.GetValue<string>() is { Length: > 0 } turnPolicy)
            {
                _approvalPolicy = turnPolicy;
            }

            if (p?["approvalsReviewer"]?.GetValue<string>() is { Length: > 0 } turnReviewer)
            {
                _approvalsReviewer = turnReviewer;
            }

            FakeIo.LogEvent("codex-turn/start", new JsonObject
            {
                ["approvalPolicy"] = _approvalPolicy,
                ["approvalsReviewer"] = _approvalsReviewer,
                ["sandboxPolicy"] = p?["sandboxPolicy"]?["type"]?.GetValue<string>(),
            });
            var prompt = string.Join("\n", (p?["input"] as JsonArray ?? []).OfType<JsonObject>().Select(i => i["text"]?.GetValue<string>() ?? ""));
            if (prompt.Contains("[fail-turn-start]", StringComparison.Ordinal))
            {
                FakeIo.Send(new JsonObject
                {
                    ["id"] = id,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32000,
                        ["message"] = "simulated turn/start rejection",
                    },
                });
                return;
            }

            var scenario = FakeIo.Scenario((_developerInstructions ?? "") + "\n" + prompt);
            var turnId = Guid.NewGuid().ToString();
            Reply(id, new JsonObject { ["turn"] = new JsonObject { ["id"] = turnId, ["status"] = "inProgress" } });
            if (FakeIo.Replay(scenario))
            {
                return;
            }

            Notify("turn/started", new JsonObject { ["threadId"] = _threadId, ["turn"] = new JsonObject { ["id"] = turnId } });

            if (FakeIo.Fails(scenario, "auth"))
            {
                Failed(turnId, "Sign in again.", "unauthorized");
                return;
            }

            // Quota report as recorded in PoC-Codex; [rate-limited] = the 5h window is used up and the turn fails.
            var limited = ((_developerInstructions ?? "") + prompt).Contains("[rate-limited]", StringComparison.Ordinal)
                          || FakeIo.Fails(scenario, "rateLimited");
            if (limited || prompt.Contains("[quota]", StringComparison.Ordinal))
            {
                var resets = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
                Notify("account/rateLimits/updated", new JsonObject
                {
                    ["rateLimits"] = new JsonObject
                    {
                        ["limitId"] = "codex",
                        ["primary"] = new JsonObject { ["usedPercent"] = limited ? 100 : 6, ["windowDurationMins"] = 300, ["resetsAt"] = resets },
                        ["secondary"] = new JsonObject { ["usedPercent"] = 17, ["windowDurationMins"] = 10080, ["resetsAt"] = resets + 86400 },
                        ["planType"] = "plus",
                        ["rateLimitReachedType"] = limited ? "rate_limit_reached" : null,
                    },
                });
            }

            if (limited)
            {
                Failed(turnId, "You've hit your usage limit.", "usageLimitExceeded");
                return;
            }

            // Think for a while before answering, to observe running steps; steering ends the wait.
            for (var waited = 0; FakeIo.Holds(scenario, waited); waited += 100)
            {
                await Task.Delay(100).ConfigureAwait(false);
                var control = Control(turnId);
                if (control == "interrupt")
                {
                    Completed(turnId, "interrupted", "");
                    return;
                }

                if (control is not null)
                {
                    FakeIo.LogEvent("codex-turn/steer", new JsonObject { ["text"] = control["steer:".Length..] });
                    break;
                }
            }

            var reply = scenario?["text"]?.GetValue<string>() ?? "Echo: " + (prompt.Length > 200 ? prompt[..200] : prompt);
            if (prompt.Contains("[mode-check]", StringComparison.Ordinal))
            {
                reply = $"policy={_approvalPolicy};reviewer={_approvalsReviewer};sandbox={_sandbox}";
            }

            if (FakeIo.Directive(prompt, "file-approval") is { } filePath)
            {
                if (_approvalPolicy is "never" or "on-request" && _sandbox == "workspace-write")
                {
                    WriteInsideWorkspace(filePath);
                    reply = "wrote " + filePath;
                }
                else
                {
                    var decision = await AskFileApprovalAsync(turnId, filePath).ConfigureAwait(false);
                    if (decision is null)
                    {
                        Completed(turnId, "interrupted", "");
                        return;
                    }

                    var accepted = decision is "accept" or "acceptForSession";
                    if (accepted)
                    {
                        WriteInsideWorkspace(filePath);
                    }

                    reply = accepted ? "wrote " + filePath : "denied " + filePath;
                }
            }

            if (FakeIo.Directive(prompt, "approval") is { } command)
            {
                if (_approvalPolicy is "never" or "on-request" && _sandbox == "workspace-write")
                {
                    if (IsForbiddenByCodexRules(command))
                    {
                        var itemId = "exec-" + Guid.NewGuid().ToString("N")[..8];
                        Notify("item/started", new JsonObject
                        {
                            ["threadId"] = _threadId,
                            ["turnId"] = turnId,
                            ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = itemId, ["command"] = command, ["status"] = "inProgress" },
                        });
                        Notify("item/completed", new JsonObject
                        {
                            ["threadId"] = _threadId,
                            ["turnId"] = turnId,
                            ["item"] = new JsonObject
                            {
                                ["type"] = "commandExecution",
                                ["id"] = itemId,
                                ["command"] = command,
                                ["status"] = "failed",
                                ["aggregatedOutput"] = "Command forbidden by execpolicy.",
                                ["exitCode"] = 1,
                            },
                        });
                        reply = "cli-denied " + command;
                    }
                    else
                    {
                        var itemId = "exec-" + Guid.NewGuid().ToString("N")[..8];
                        Notify("item/started", new JsonObject
                        {
                            ["threadId"] = _threadId,
                            ["turnId"] = turnId,
                            ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = itemId, ["command"] = command, ["status"] = "inProgress" },
                        });
                        Notify("item/completed", new JsonObject
                        {
                            ["threadId"] = _threadId,
                            ["turnId"] = turnId,
                            ["item"] = new JsonObject
                            {
                                ["type"] = "commandExecution",
                                ["id"] = itemId,
                                ["command"] = command,
                                ["status"] = "completed",
                                ["aggregatedOutput"] = "ok",
                                ["exitCode"] = 0,
                            },
                        });
                        reply = "ran " + command;
                    }
                }
                else
                {
                    var decision = await AskApprovalAsync(turnId, command).ConfigureAwait(false);
                    if (decision is null)
                    {
                        Completed(turnId, "interrupted", "");
                        return;
                    }

                    var accepted = decision is "accept" or "acceptForSession";
                    if (accepted)
                    {
                        var itemId = "exec-" + Guid.NewGuid().ToString("N")[..8];
                        Notify("item/started", new JsonObject
                        {
                            ["threadId"] = _threadId,
                            ["turnId"] = turnId,
                            ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = itemId, ["command"] = command, ["status"] = "inProgress" },
                        });
                        Notify("item/completed", new JsonObject
                        {
                            ["threadId"] = _threadId,
                            ["turnId"] = turnId,
                            ["item"] = new JsonObject
                            {
                                ["type"] = "commandExecution",
                                ["id"] = itemId,
                                ["command"] = command,
                                ["status"] = "completed",
                                ["aggregatedOutput"] = "ok",
                                ["exitCode"] = 0,
                            },
                        });
                    }

                    reply = accepted ? "ran " + command : "denied " + command;
                }
            }

            // A command the sandbox could not run: Codex asks to run it outside, unless its policy is "never".
            if (FakeIo.Directive(prompt, "escalate") is { } outside)
            {
                var decision = _approvalPolicy == "never" ? "decline" : await AskApprovalAsync(turnId, outside).ConfigureAwait(false);
                if (decision is null)
                {
                    Completed(turnId, "interrupted", "");
                    return;
                }

                reply = decision is "accept" or "acceptForSession" ? "ran outside " + outside : "denied " + outside;
            }

            FakeIo.WriteFiles(scenario);
            if (FakeIo.Fails(scenario, "error"))
            {
                Failed(turnId, "The scripted turn failed.", "other");
                return;
            }

            var slow = prompt.Contains("[slow]", StringComparison.Ordinal);
            var messageId = "msg_" + Guid.NewGuid().ToString("N")[..10];
            var sent = new System.Text.StringBuilder();
            var text = slow ? string.Concat(Enumerable.Repeat(reply + " ", 30)) : reply;
            foreach (var chunk in FakeIo.Chunks(text, slow ? 8 : 16))
            {
                if (slow)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    var control = Control(turnId);
                    if (control == "interrupt")
                    {
                        Completed(turnId, "interrupted", sent.ToString(), messageId);
                        return;
                    }

                    if (control is { } steer && steer.StartsWith("steer:", StringComparison.Ordinal))
                    {
                        // Steering lands in the running turn: the final answer reflects it.
                        sent.Clear();
                        sent.Append("STEERED: ").Append(steer["steer:".Length..]);
                        Delta(turnId, messageId, sent.ToString());
                        Completed(turnId, "completed", sent.ToString(), messageId);
                        return;
                    }
                }

                sent.Append(chunk);
                Delta(turnId, messageId, chunk);
            }

            var final = scenario?["structured"] is { } structured ? structured.ToJsonString() : sent.ToString();
            Notify("thread/tokenUsage/updated", new JsonObject
            {
                ["threadId"] = _threadId,
                ["turnId"] = turnId,
                ["tokenUsage"] = new JsonObject
                {
                    ["total"] = new JsonObject { ["inputTokens"] = 100, ["outputTokens"] = final.Length / 4, ["cachedInputTokens"] = 0 },
                    ["last"] = new JsonObject
                    {
                        ["inputTokens"] = scenario?["contextTokens"]?.GetValue<int>() ?? 100,
                        ["outputTokens"] = final.Length / 4,
                        ["cachedInputTokens"] = 0,
                    },
                },
            });
            Completed(turnId, "completed", final, messageId);
        }

        /// <summary>Handles turn/interrupt and turn/steer that arrive while streaming; other requests wait.</summary>
        private string? Control(string turnId)
        {
            while (_input.TryRead(out var msg))
            {
                var method = msg["method"]?.GetValue<string>();
                var id = msg["id"]?.DeepClone();
                if (method == "turn/interrupt" && id is not null)
                {
                    Reply(id, []);
                    return "interrupt";
                }

                if (method == "turn/steer" && id is not null)
                {
                    Reply(id, new JsonObject { ["turnId"] = turnId });
                    var text = string.Join("\n", (msg["params"]?["input"] as JsonArray ?? []).OfType<JsonObject>().Select(i => i["text"]?.GetValue<string>() ?? ""));
                    return "steer:" + text;
                }

                _pending.Enqueue(msg);
            }

            return null;
        }

        private async Task<string?> AskFileApprovalAsync(string turnId, string filePath)
        {
            var requestId = _serverRequest++;
            var itemId = "patch-" + requestId;
            Notify("item/started", new JsonObject
            {
                ["threadId"] = _threadId,
                ["turnId"] = turnId,
                ["item"] = new JsonObject
                {
                    ["type"] = "fileChange",
                    ["id"] = itemId,
                    ["status"] = "inProgress",
                    ["changes"] = new JsonArray(new JsonObject
                    {
                        ["path"] = filePath,
                        ["kind"] = new JsonObject
                        {
                            ["type"] = "create",
                        },
                        ["diff"] = "+hello\n",
                    }),
                },
            });

            // Real Codex 0.175.0 FileChangeRequestApprovalParams omits changes; they arrive on item/started above.
            FakeIo.Send(new JsonObject
            {
                ["method"] = "item/fileChange/requestApproval",
                ["id"] = requestId,
                ["params"] = new JsonObject
                {
                    ["threadId"] = _threadId,
                    ["turnId"] = turnId,
                    ["itemId"] = itemId,
                    ["startedAtMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                },
            });
            while (await ReadAsync().ConfigureAwait(false) is { } msg)
            {
                if (msg["method"] is null && msg["id"] is JsonValue v && v.TryGetValue<int>(out var rid) && rid == requestId)
                {
                    return msg["result"]?["decision"]?.GetValue<string>() ?? "decline";
                }

                if (msg["method"]?.GetValue<string>() == "turn/interrupt" && msg["id"] is { } iid)
                {
                    Reply(iid.DeepClone(), []);
                    return null;
                }

                _pending.Enqueue(msg);
            }

            return null;
        }

        private async Task<string?> AskApprovalAsync(string turnId, string command)
        {
            var requestId = _serverRequest++;
            FakeIo.Send(new JsonObject
            {
                ["method"] = "item/commandExecution/requestApproval",
                ["id"] = requestId,
                ["params"] = new JsonObject
                {
                    ["kind"] = "command",
                    ["threadId"] = _threadId,
                    ["turnId"] = turnId,
                    ["itemId"] = "exec-" + requestId,
                    ["command"] = command,
                    ["cwd"] = Environment.CurrentDirectory,
                    ["availableDecisions"] = new JsonArray("accept", "acceptForSession", "decline", "cancel"),
                },
            });
            while (await ReadAsync().ConfigureAwait(false) is { } msg)
            {
                if (msg["method"] is null && msg["id"] is JsonValue v && v.TryGetValue<int>(out var rid) && rid == requestId)
                {
                    return msg["result"]?["decision"]?.GetValue<string>() ?? "decline";
                }

                if (msg["method"]?.GetValue<string>() == "turn/interrupt" && msg["id"] is { } iid)
                {
                    Reply(iid.DeepClone(), []);
                    return null;
                }

                _pending.Enqueue(msg);
            }

            return null;
        }

        private void Delta(string turnId, string itemId, string delta) =>
            Notify("item/agentMessage/delta", new JsonObject { ["threadId"] = _threadId, ["turnId"] = turnId, ["itemId"] = itemId, ["delta"] = delta });

        private void Completed(string turnId, string status, string text, string? itemId = null)
        {
            if (itemId is not null)
            {
                Notify("item/completed", new JsonObject
                {
                    ["threadId"] = _threadId,
                    ["turnId"] = turnId,
                    ["item"] = new JsonObject { ["type"] = "agentMessage", ["id"] = itemId, ["text"] = text },
                });
            }

            Notify("turn/completed", new JsonObject
            {
                ["threadId"] = _threadId,
                ["turn"] = new JsonObject { ["id"] = turnId, ["status"] = status, ["error"] = null },
            });
        }

        private void Failed(string turnId, string message, string info) =>
            Notify("turn/completed", new JsonObject
            {
                ["threadId"] = _threadId,
                ["turn"] = new JsonObject
                {
                    ["id"] = turnId,
                    ["status"] = "failed",
                    ["error"] = new JsonObject { ["message"] = message, ["codexErrorInfo"] = info },
                },
            });

        private static void WriteInsideWorkspace(string filePath)
        {
            var full = Path.GetFullPath(Path.IsPathRooted(filePath) ? filePath : Path.Combine(Environment.CurrentDirectory, filePath));
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.CurrentDirectory));
            if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "edited\n");
            }
        }

        private static bool IsForbiddenByCodexRules(string command)
        {
            var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrWhiteSpace(codexHome))
            {
                return false;
            }

            var rulesPath = Path.Combine(codexHome, "rules", "kanbanshift.rules");
            if (!File.Exists(rulesPath))
            {
                return false;
            }

            var rules = File.ReadAllText(rulesPath);
            if (!rules.Contains("decision = \"forbidden\"", StringComparison.Ordinal))
            {
                return false;
            }

            var normalized = command.Trim();
            string[] forbiddenPrefixes =
            [
                "git push",
                "git commit",
                "git merge",
                "git rebase",
                "git cherry-pick",
                "git reset --hard",
                "git clean",
                "git switch",
                "git checkout",
                "git branch -d",
                "git branch -D",
                "git branch --delete",
                "git branch -m",
                "git branch -M",
                "git branch --move",
                "git branch -f",
                "git branch --force",
                "git worktree remove",
                "git worktree prune",
                "git worktree move",
                "git update-ref",
                "git filter-branch",
                "git filter-repo",
                "git credential",
                "cmdkey",
                "vaultcmd",
            ];
            return forbiddenPrefixes.Any(prefix =>
                normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase));
        }

        private static void Reply(JsonNode id, JsonObject result) => FakeIo.Send(new JsonObject { ["id"] = id, ["result"] = result });

        private static void Notify(string method, JsonObject p) => FakeIo.Send(new JsonObject { ["method"] = method, ["params"] = p });
    }
}
