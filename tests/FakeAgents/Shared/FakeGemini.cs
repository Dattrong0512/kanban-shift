using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FakeAgents;

/// <summary>
/// Gemini CLI double supporting both Agent Client Protocol (<c>--acp</c>, JSON-RPC 2.0 NDJSON) and legacy headless
/// <c>--prompt --output-format stream-json --approval-mode plan</c>.
/// Prompt directives: [slow], [tool], [approval:command], [write:path], [auth-expired], [quota], [rate-limited].
/// </summary>
internal static class FakeGemini
{
    private const string DefaultHelp = """
        Usage: gemini [options]
          --acp                                Starts the agent in ACP mode
          --prompt <text>                      Run non-interactively
          --output-format <text|json|stream-json>
          --approval-mode <default|auto_edit|yolo|plan>  Approval mode
          --policy <path>                      Additional policy files
          --admin-policy <path>                Additional admin policy files
          --resume <session-id>                Resume a previous session
          --allowed-mcp-server-names <names>   Restrict MCP servers
          --model <model>                      Model name
        """;

    private const string AgyHelp =
        """
        Usage: agy.exe acp [flags]
          --gemini-dir                         Path where Gemini files are stored
          --include-default-customizations     Include default customizations
        """;

    /// <summary>A copy of this program named agy.exe acts as Antigravity CLI.</summary>
    private static readonly bool IsAgy = Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "agy";

    public static async Task<int> RunAsync(string[] args)
    {
        if (IsAgy && args is ["acp", "--help"])
        {
            Console.WriteLine(AgyHelp);
            return 0;
        }

        if (IsAgy && args is ["models"])
        {
            Console.WriteLine("gemini-test-high\tGemini Test (High)\ngemini-test-low\tGemini Test (Low)\ngemini-plain\tGemini Plain");
            return 0;
        }

        if (args.Contains("--version"))
        {
            Console.WriteLine(FakeIo.Setting("version") ?? "0.74.0");
            return 0;
        }

        if (args.Contains("--help"))
        {
            Console.WriteLine(FakeIo.Setting("help") ?? DefaultHelp);
            return 0;
        }

        if (args.Length >= 2 && args[0] == "models" && args[1] == "list")
        {
            if (FakeIo.Flag("modelsUnsupported", false))
            {
                Console.Error.WriteLine("Unknown command: models");
                return 1;
            }

            var customModels = FakeIo.Setting("modelsJson");
            if (customModels is not null)
            {
                Console.WriteLine(customModels);
                return 0;
            }

            Console.WriteLine("""
                [
                  {
                    "id": "gemini-2.5-pro",
                    "displayName": "Gemini 2.5 Pro",
                    "description": "Best for complex coding and reasoning",
                    "isDefault": true
                  },
                  {
                    "id": "gemini-2.5-flash",
                    "displayName": "Gemini 2.5 Flash",
                    "description": "Fast everyday assistant"
                  }
                ]
                """);
            return 0;
        }

        if (args.Contains(IsAgy ? "acp" : "--acp"))
        {
            return await RunAcpAsync(args).ConfigureAwait(false);
        }

        return await RunHeadlessAsync(args).ConfigureAwait(false);
    }

    // ================================================================ ACP JSON-RPC 2.0 server

    private static async Task<int> RunAcpAsync(string[] args)
    {
        var reader = FakeIo.StartReader();
        var pendingClientReplies = new ConcurrentDictionary<long, TaskCompletionSource<JsonObject>>();
        long nextServerId = 0;

        var mode = ToAcpMode(FakeIo.ArgValue(args, "--approval-mode"));
        var model = FakeIo.ArgValue(args, "--model") ?? "gemini-2.5-pro";
        var policyPath = FakeIo.ArgValue(args, "--policy");
        var policyText = policyPath is not null && File.Exists(policyPath) ? File.ReadAllText(policyPath) : string.Empty;
        var systemPath = Environment.GetEnvironmentVariable("GEMINI_SYSTEM_MD");
        var systemPrompt = systemPath is not null && File.Exists(systemPath) ? File.ReadAllText(systemPath) : string.Empty;

        string? sessionId = null;
        CancellationTokenSource? promptCts = null;
        Task? activePrompt = null;

        await foreach (var msg in reader.ReadAllAsync().ConfigureAwait(false))
        {
            var method = msg["method"]?.GetValue<string>();
            var id = msg["id"];

            // Client response to one of our session/request_permission server requests.
            if (method is null && id is JsonValue idVal && idVal.TryGetValue<long>(out var replyId)
                && pendingClientReplies.TryRemove(replyId, out var tcs))
            {
                tcs.TrySetResult(msg["result"] as JsonObject ?? []);
                continue;
            }

            var parameters = msg["params"] as JsonObject;
            switch (method)
            {
                case "initialize":
                    SendResult(id, new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject
                        {
                            ["name"] = "gemini-cli",
                            ["title"] = "Gemini CLI",
                            ["version"] = FakeIo.Setting("version") ?? "0.74.0",
                        },
                        ["agentCapabilities"] = new JsonObject
                        {
                            ["loadSession"] = true,
                            ["mcpCapabilities"] = new JsonObject
                            {
                                ["http"] = true,
                                ["sse"] = true,
                            },
                        },
                    });
                    break;

                case "session/new":
                    if (FakeIo.Flag("authExpiredOnStart", false))
                    {
                        SendError(id, -32000, "Authentication required.");
                        break;
                    }

                    sessionId = "gem_" + Guid.NewGuid().ToString("N")[..12];
                    if (IsAgy)
                    {
                        systemPrompt = parameters?["_meta"]?["antigravity"]?["systemPrompt"]?["append"]?.GetValue<string>() ?? "";
                    }

                    FakeIo.LogEvent("session/new", new JsonObject
                    {
                        ["sessionId"] = sessionId,
                        ["mode"] = mode,
                        ["mcpServers"] = ExtractMcpNames(parameters?["mcpServers"] as JsonArray),
                    });
                    SendResult(id, new JsonObject
                    {
                        ["sessionId"] = sessionId,
                        ["modes"] = new JsonObject
                        {
                            ["currentModeId"] = mode,
                        },
                        ["models"] = new JsonObject
                        {
                            ["currentModelId"] = model,
                        },
                    });
                    break;

                case "session/load":
                    if (FakeIo.Flag("authExpiredOnStart", false))
                    {
                        SendError(id, -32000, "Authentication required.");
                        break;
                    }

                    sessionId = parameters?["sessionId"]?.GetValue<string>() ?? ("gem_" + Guid.NewGuid().ToString("N")[..12]);
                    FakeIo.LogEvent("session/load", new JsonObject
                    {
                        ["sessionId"] = sessionId,
                        ["mode"] = mode,
                    });
                    // Mirror real Gemini CLI streamHistory() replay so tests confirm the adapter suppresses history duplicates.
                    SendUpdate(sessionId, new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = "HISTORICAL_REPLAY_IGNORED",
                        },
                    });
                    SendResult(id, new JsonObject
                    {
                        ["sessionId"] = sessionId,
                        ["modes"] = new JsonObject
                        {
                            ["currentModeId"] = mode,
                        },
                        ["models"] = new JsonObject
                        {
                            ["currentModelId"] = model,
                        },
                    });
                    break;

                case "session/set_config_option" when IsAgy:
                    FakeIo.LogEvent("session/set_config_option", new JsonObject
                    {
                        [parameters!["configId"]!.GetValue<string>()] = parameters["value"]!.GetValue<string>(),
                    });
                    SendResult(id, new JsonObject());
                    break;

                case "session/set_mode":
                    var nextMode = parameters?["modeId"]?.GetValue<string>() ?? string.Empty;
                    FakeIo.LogEvent("session/set_mode", new JsonObject
                    {
                        ["modeId"] = nextMode,
                    });
                    if (FakeIo.Flag("rejectModeSwitch", false))
                    {
                        SendError(id, -32602, "Approval mode switch rejected by CLI.");
                        break;
                    }

                    mode = nextMode;
                    if (sessionId is not null)
                    {
                        // Mirror real Gemini CLI handleApprovalModeChanged() chunk so tests confirm the adapter filters it.
                        SendUpdate(sessionId, new JsonObject
                        {
                            ["sessionUpdate"] = "agent_message_chunk",
                            ["content"] = new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = "[MODE_UPDATE] " + mode,
                            },
                        });
                    }

                    SendResult(id, new JsonObject());
                    break;

                case "session/cancel":
                    FakeIo.LogEvent("session/cancel", new JsonObject
                    {
                        ["sessionId"] = sessionId ?? string.Empty,
                    });
                    promptCts?.Cancel();
                    foreach (var (_, pending) in pendingClientReplies)
                    {
                        pending.TrySetResult(new JsonObject
                        {
                            ["outcome"] = new JsonObject
                            {
                                ["outcome"] = "cancelled",
                            },
                        });
                    }

                    break;

                case "session/prompt":
                    if (activePrompt is not null)
                    {
                        await activePrompt.ConfigureAwait(false);
                    }

                    promptCts?.Dispose();
                    promptCts = new CancellationTokenSource();
                    var turnId = id?.DeepClone();
                    var turnSession = sessionId ?? parameters?["sessionId"]?.GetValue<string>() ?? "gem_unknown";
                    var turnMode = mode;
                    var promptText = ExtractPromptText(parameters?["prompt"] as JsonArray);
                    var cts = promptCts;
                    activePrompt = Task.Run(() => HandleAcpPromptAsync(
                        turnId,
                        turnSession,
                        turnMode,
                        promptText,
                        systemPrompt,
                        policyText,
                        pendingClientReplies,
                        () => Interlocked.Increment(ref nextServerId),
                        cts.Token));
                    break;

                default:
                    if (id is not null)
                    {
                        SendError(id, -32601, "Method not found: " + method);
                    }

                    break;
            }
        }

        if (activePrompt is not null)
        {
            promptCts?.Cancel();
            try
            {
                await activePrompt.ConfigureAwait(false);
            }
            catch
            {
                // Exiting.
            }
        }

        promptCts?.Dispose();
        return 0;
    }

    private static async Task HandleAcpPromptAsync(
        JsonNode? requestId,
        string sessionId,
        string mode,
        string prompt,
        string systemPrompt,
        string policyText,
        ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> pendingClientReplies,
        Func<long> nextServerId,
        CancellationToken ct)
    {
        var scenario = FakeIo.Scenario(systemPrompt + "\n" + prompt);
        FakeIo.LogEvent("session/prompt", new JsonObject
        {
            ["text"] = prompt,
        });

        if (prompt.Contains("[auth-expired]", StringComparison.Ordinal) || FakeIo.Fails(scenario, "auth"))
        {
            SendError(requestId, -32000, "OAuth credentials expired. Please login again.");
            return;
        }

        if ((systemPrompt + prompt).Contains("[rate-limited]", StringComparison.Ordinal) || FakeIo.Fails(scenario, "rateLimited"))
        {
            SendError(requestId, 429, "429 RESOURCE_EXHAUSTED: Quota exceeded for Gemini CLI.");
            return;
        }

        try
        {
            for (var waited = 0; FakeIo.Holds(scenario, waited); waited += 100)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            SendPromptCancelled(requestId);
            return;
        }

        var isPlan = string.Equals(mode, "plan", StringComparison.OrdinalIgnoreCase);
        var isAutoEdit = string.Equals(mode, "autoEdit", StringComparison.OrdinalIgnoreCase);
        var isYolo = string.Equals(mode, "yolo", StringComparison.OrdinalIgnoreCase);
        var reply = BuildReply(prompt, scenario);

        // Shell command directive: [approval:<command>]
        if (FakeIo.Directive(prompt, "approval") is { } command)
        {
            var toolId = "tool_" + Guid.NewGuid().ToString("N")[..8];
            if (isPlan || IsCommandDeniedByPolicy(policyText, command))
            {
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = toolId,
                    ["status"] = "in_progress",
                    ["title"] = command,
                    ["kind"] = "execute",
                });
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = toolId,
                    ["status"] = "failed",
                    ["kind"] = "execute",
                    ["content"] = new JsonArray(TextContent(isPlan
                        ? "Tool execution denied in read-only plan mode."
                        : "Blocked by KanbanShift D15/D26 safety policy.")),
                });
                reply = "denied " + command;
            }
            else if (isYolo)
            {
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = toolId,
                    ["status"] = "in_progress",
                    ["title"] = command,
                    ["kind"] = "execute",
                });
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = toolId,
                    ["status"] = "completed",
                    ["kind"] = "execute",
                    ["content"] = new JsonArray(TextContent("ran " + command)),
                });
                reply = "allowed " + command;
            }
            else
            {
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = toolId,
                    ["status"] = "pending",
                    ["title"] = command,
                    ["kind"] = "execute",
                });
                var decision = await RequestPermissionAsync(
                    sessionId,
                    new JsonObject
                    {
                        ["toolCallId"] = toolId,
                        ["status"] = "pending",
                        ["title"] = command,
                        ["kind"] = "execute",
                    },
                    pendingClientReplies,
                    nextServerId,
                    ct).ConfigureAwait(false);
                if (decision == "cancelled")
                {
                    SendPromptCancelled(requestId);
                    return;
                }

                var allowed = decision == "proceed_once";
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = toolId,
                    ["status"] = allowed ? "completed" : "failed",
                    ["kind"] = "execute",
                    ["content"] = new JsonArray(TextContent(allowed ? "ran " + command : "Tool canceled by user.")),
                });
                if (IsAgy && !allowed)
                {
                    // The real CLI ends the turn without a word after a refusal by the host.
                    SendResult(requestId, new JsonObject
                    {
                        ["stopReason"] = "end_turn",
                    });
                    return;
                }

                reply = (allowed ? "allowed " : "denied ") + command;
            }
        }

        // Write directive: [write:<path>] or scenario writeFiles.
        var targetPath = FakeIo.Directive(prompt, "write");
        if (targetPath is not null || scenario?["writeFiles"] is JsonObject)
        {
            var relPath = targetPath ?? (scenario?["writeFiles"] as JsonObject)?.Select(p => p.Key).FirstOrDefault() ?? "blocked.txt";
            var fullPath = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, relPath));
            var toolId = "tool_" + Guid.NewGuid().ToString("N")[..8];
            if (isPlan || IsPathDeniedByPolicy(policyText, fullPath))
            {
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = toolId,
                    ["status"] = "in_progress",
                    ["title"] = "Write " + relPath,
                    ["kind"] = "edit",
                    ["locations"] = new JsonArray(new JsonObject { ["path"] = fullPath }),
                });
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = toolId,
                    ["status"] = "failed",
                    ["kind"] = "edit",
                    ["content"] = new JsonArray(TextContent(isPlan
                        ? "Write tools are disabled in read-only plan mode."
                        : "Blocked by KanbanShift D15 policy.")),
                });
                reply = "read-only refused write to " + relPath;
            }
            else if (isAutoEdit || isYolo)
            {
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = toolId,
                    ["status"] = "in_progress",
                    ["title"] = "Write " + relPath,
                    ["kind"] = "edit",
                    ["locations"] = new JsonArray(new JsonObject { ["path"] = fullPath }),
                });
                ApplyWrite(scenario, fullPath);
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = toolId,
                    ["status"] = "completed",
                    ["kind"] = "edit",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "diff",
                        ["path"] = fullPath,
                        ["oldText"] = string.Empty,
                        ["newText"] = "written\n",
                    }),
                });
                if (scenario is null)
                {
                    reply = "wrote " + relPath;
                }
            }
            else
            {
                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = toolId,
                    ["status"] = "pending",
                    ["title"] = "Write " + relPath,
                    ["kind"] = "edit",
                    ["locations"] = new JsonArray(new JsonObject { ["path"] = fullPath }),
                });
                var decision = await RequestPermissionAsync(
                    sessionId,
                    new JsonObject
                    {
                        ["toolCallId"] = toolId,
                        ["status"] = "pending",
                        ["title"] = "Write " + relPath,
                        ["kind"] = "edit",
                        ["locations"] = new JsonArray(new JsonObject { ["path"] = fullPath }),
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "diff",
                            ["path"] = fullPath,
                            ["oldText"] = string.Empty,
                            ["newText"] = "written\n",
                        }),
                    },
                    pendingClientReplies,
                    nextServerId,
                    ct).ConfigureAwait(false);
                if (decision == "cancelled")
                {
                    SendPromptCancelled(requestId);
                    return;
                }

                var allowed = decision == "proceed_once";
                if (allowed)
                {
                    ApplyWrite(scenario, fullPath);
                }

                SendUpdate(sessionId, new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = toolId,
                    ["status"] = allowed ? "completed" : "failed",
                    ["kind"] = "edit",
                    ["content"] = new JsonArray(TextContent(allowed ? "wrote " + relPath : "Edit canceled by user.")),
                });
                if (scenario is null)
                {
                    reply = (allowed ? "wrote " : "denied ") + relPath;
                }
            }
        }

        if (FakeIo.Fails(scenario, "error"))
        {
            SendError(requestId, -32603, "The scripted turn failed.");
            return;
        }

        if (prompt.Contains("[tool]", StringComparison.Ordinal))
        {
            var toolId = "tool_" + Guid.NewGuid().ToString("N")[..8];
            var readmePath = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "README.md"));
            SendUpdate(sessionId, new JsonObject
            {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = toolId,
                ["status"] = "in_progress",
                ["title"] = "Read README.md",
                ["kind"] = "read",
                ["locations"] = new JsonArray(new JsonObject { ["path"] = readmePath }),
            });
            SendUpdate(sessionId, new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update",
                ["toolCallId"] = toolId,
                ["status"] = "completed",
                ["kind"] = "read",
                ["content"] = new JsonArray(TextContent("# readme")),
            });
        }

        var slow = prompt.Contains("[slow]", StringComparison.Ordinal);
        var payload = slow ? string.Concat(Enumerable.Repeat(reply + " ", 30)) : reply;
        foreach (var chunk in FakeIo.Chunks(payload, slow ? 8 : 16))
        {
            if (ct.IsCancellationRequested)
            {
                SendPromptCancelled(requestId);
                return;
            }

            if (slow)
            {
                try
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    SendPromptCancelled(requestId);
                    return;
                }
            }

            SendUpdate(sessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = chunk,
                },
            });
        }

        var outputTokens = Math.Max(1, payload.Length / 4);
        if (prompt.Contains("[quota]", StringComparison.Ordinal))
        {
            SendUpdate(sessionId, new JsonObject
            {
                ["sessionUpdate"] = "usage_update",
                ["used"] = 100 + outputTokens,
                ["size"] = 1_000_000,
            });
        }

        SendResult(requestId, new JsonObject
        {
            ["stopReason"] = "end_turn",
            ["usage"] = new JsonObject
            {
                ["inputTokens"] = 100,
                ["outputTokens"] = outputTokens,
                ["totalTokens"] = 100 + outputTokens,
            },
        });
    }

    private static async Task<string> RequestPermissionAsync(
        string sessionId,
        JsonObject toolCall,
        ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> pendingClientReplies,
        Func<long> nextServerId,
        CancellationToken ct)
    {
        var serverId = nextServerId();
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingClientReplies[serverId] = tcs;
        FakeIo.LogEvent("session/request_permission", new JsonObject
        {
            ["kind"] = toolCall["kind"]?.GetValue<string>(),
            ["title"] = toolCall["title"]?.GetValue<string>(),
        });
        FakeIo.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = serverId,
            ["method"] = "session/request_permission",
            ["params"] = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["options"] = new JsonArray(
                    new JsonObject { ["optionId"] = IsAgy ? "allow" : "proceed_once", ["name"] = "Allow once", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = IsAgy ? "deny" : "cancel", ["name"] = "Deny", ["kind"] = "reject_once" }),
                ["toolCall"] = toolCall,
            },
        });

        try
        {
            var result = await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
            var outcome = result["outcome"] as JsonObject;
            var outcomeType = outcome?["outcome"]?.GetValue<string>();
            if (string.Equals(outcomeType, "cancelled", StringComparison.OrdinalIgnoreCase))
            {
                return "cancelled";
            }

            return outcome?["optionId"]?.GetValue<string>() switch
            {
                "allow" when IsAgy => "proceed_once",
                { } option => option,
                null => "cancel",
            };
        }
        catch (OperationCanceledException)
        {
            pendingClientReplies.TryRemove(serverId, out _);
            return "cancelled";
        }
    }

    private static void ApplyWrite(JsonObject? scenario, string fullPath)
    {
        if (scenario?["writeFiles"] is JsonObject)
        {
            FakeIo.WriteFiles(scenario);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, "written\n");
    }

    private static string BuildReply(string prompt, JsonObject? scenario)
    {
        if (scenario?["structured"] is { } structured)
        {
            var json = structured.ToJsonString();
            if (scenario["fenced"] is JsonValue fv && fv.TryGetValue<bool>(out var fenced) && fenced)
            {
                return "```json\n" + json + "\n```";
            }

            return json;
        }

        return scenario?["text"]?.GetValue<string>() ?? "Echo: " + (prompt.Length > 200 ? prompt[..200] : prompt);
    }

    private static bool IsCommandDeniedByPolicy(string policyText, string command)
    {
        if (string.IsNullOrWhiteSpace(policyText))
        {
            return false;
        }

        var trimmed = command.Trim();
        foreach (Match match in Regex.Matches(policyText, "\"(git [^\"]+|cmdkey|vaultcmd)\""))
        {
            var prefix = match.Groups[1].Value;
            if (trimmed.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPathDeniedByPolicy(string policyText, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(policyText))
        {
            return false;
        }

        return fullPath.Contains(@"\.git\", StringComparison.OrdinalIgnoreCase)
               || fullPath.EndsWith(@"\.git", StringComparison.OrdinalIgnoreCase)
               || fullPath.Contains(@"\.ssh\", StringComparison.OrdinalIgnoreCase)
               || fullPath.Contains(@"\.gemini\", StringComparison.OrdinalIgnoreCase);
    }

    private static string ToAcpMode(string? cliArg) => cliArg switch
    {
        "plan" => "plan",
        "auto_edit" or "autoEdit" => "autoEdit",
        "yolo" => "yolo",
        _ => "default",
    };

    private static string ExtractPromptText(JsonArray? blocks)
    {
        if (blocks is null)
        {
            return string.Empty;
        }

        return string.Concat(blocks.OfType<JsonObject>().Select(b => b["text"]?.GetValue<string>() ?? string.Empty));
    }

    private static JsonArray ExtractMcpNames(JsonArray? servers)
    {
        var arr = new JsonArray();
        if (servers is not null)
        {
            foreach (var s in servers.OfType<JsonObject>())
            {
                if (s["name"]?.GetValue<string>() is { } name)
                {
                    arr.Add(name);
                }
            }
        }

        return arr;
    }

    private static JsonObject TextContent(string text) => new()
    {
        ["type"] = "content",
        ["content"] = new JsonObject
        {
            ["type"] = "text",
            ["text"] = text,
        },
    };

    private static void SendUpdate(string sessionId, JsonObject update) =>
        FakeIo.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["update"] = update,
            },
        });

    private static void SendResult(JsonNode? id, JsonNode result) =>
        FakeIo.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result,
        });

    private static void SendError(JsonNode? id, int code, string message) =>
        FakeIo.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        });

    private static void SendPromptCancelled(JsonNode? id) =>
        SendResult(id, new JsonObject
        {
            ["stopReason"] = "cancelled",
        });

    // ================================================================ Legacy headless stream-json fallback

    private static async Task<int> RunHeadlessAsync(string[] args)
    {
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
                ["parameters"] = new JsonObject { ["command"] = command },
            });
            FakeIo.Send(new JsonObject
            {
                ["type"] = "tool_result",
                ["tool_id"] = toolId,
                ["status"] = "error",
                ["output"] = "Tool execution denied in read-only plan mode.",
            });
            reply = "denied " + command;
        }

        if (FakeIo.Directive(prompt, "write") is { } path && readOnly)
        {
            var toolId = "tool_" + Guid.NewGuid().ToString("N")[..8];
            FakeIo.Send(new JsonObject
            {
                ["type"] = "tool_use",
                ["tool_id"] = toolId,
                ["tool_name"] = "write_file",
                ["parameters"] = new JsonObject { ["file_path"] = path },
            });
            FakeIo.Send(new JsonObject
            {
                ["type"] = "tool_result",
                ["tool_id"] = toolId,
                ["status"] = "error",
                ["output"] = "Write tools are disabled in read-only plan mode.",
            });
            reply = "read-only refused write to " + path;
        }

        foreach (var chunk in FakeIo.Chunks(reply, 16))
        {
            FakeIo.Send(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "assistant",
                ["content"] = chunk,
                ["delta"] = true,
            });
        }

        FakeIo.Send(new JsonObject
        {
            ["type"] = "result",
            ["status"] = "success",
            ["stats"] = new JsonObject
            {
                ["total_tokens"] = 100 + reply.Length / 4,
            },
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
