using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>Automatic model and provider fallback selection and end-to-end workflow retry behavior.</summary>
public sealed class ModelFallbackTests
{
    private static readonly AgentCapabilities WriteCapable = new(
        SteeringMode.Queued,
        Resume: true,
        Interrupt: true,
        NativeStructuredOutput: true,
        ApprovalRequests: true,
        ReadOnly: true);

    private static readonly AgentCapabilities ReadOnlyReviewCapable = new(
        SteeringMode.None,
        Resume: false,
        Interrupt: true,
        NativeStructuredOutput: false,
        ApprovalRequests: false,
        ReadOnly: true,
        StructuredOutputFallback: true);

    private static ProviderStatusDto MakeProvider(
        ProviderKind kind,
        AuthState authState = AuthState.LoggedIn,
        bool installed = true,
        IReadOnlyList<ModelDto>? models = null,
        IReadOnlyList<ProfileDto>? profiles = null,
        ProviderQuotaDto? quota = null) =>
        new(
            kind,
            ModelFallbackSelector.DisplayNameOf(kind),
            installed,
            installed ? $@"C:\tools\{kind}.exe" : null,
            PathOverridden: false,
            Version: "1.0.0",
            VerifiedVersion: "1.0.0",
            VersionVerified: true,
            new ProviderAuthDto(authState, "oauth", "pro", "dev@example.com", null, 1_000),
            models ?? kind switch
            {
                ProviderKind.ClaudeCode =>
                [
                    new ModelDto("claude-sonnet-4-6", "Claude Sonnet 4.6", IsDefault: true),
                    new ModelDto("claude-opus-4-6", "Claude Opus 4.6", IsDefault: false),
                ],
                ProviderKind.Codex =>
                [
                    new ModelDto("gpt-6.2-sol", "GPT-6.2 Sol", IsDefault: true),
                    new ModelDto("gpt-6.2-mini", "GPT-6.2 Mini", IsDefault: false),
                ],
                _ =>
                [
                    new ModelDto("gemini-2.5-pro", "Gemini 2.5 Pro", IsDefault: true),
                ],
            },
            profiles ??
            [
                new ProfileDto($"prof-{kind}", kind, "Subscription", ProfileAuthMode.Subscription, HasKey: false, DefaultModel: null, IsDefault: true),
            ],
            LoginCommand: "login",
            InstallHint: "install",
            SandboxStatus: "ready",
            DetectedAt: 1_000,
            Quota: quota);

    [Fact]
    public void Selector_prefers_another_model_on_same_provider_for_model_errors_then_falls_back_to_other_provider()
    {
        var providers = new[]
        {
            MakeProvider(ProviderKind.ClaudeCode),
            MakeProvider(ProviderKind.Codex),
        };
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Broken custom model falls back to the provider's default model first.
        var first = ModelFallbackSelector.Select(new ModelFallbackRequest(
            ProviderKind.ClaudeCode,
            CurrentProfileId: null,
            CurrentModel: "claude-broken-99",
            FailureCode: "model_not_found",
            FailureDetail: "Model 'claude-broken-99' not found",
            IsReviewStep: false,
            IsSessionFailed: false,
            providers,
            tried,
            _ => WriteCapable,
            NowMs: 10_000));
        Assert.NotNull(first);
        Assert.False(first!.SwitchedProvider);
        Assert.Equal(ProviderKind.ClaudeCode, first.Provider);
        Assert.Equal("claude-sonnet-4-6", first.Model);
        Assert.Null(first.Effort);

        // If default model then fails with a 503 overloaded detail under generic agent_error/step_failed, try next Claude model.
        tried.Add(ModelFallbackSelector.PairKey(ProviderKind.ClaudeCode, "claude-broken-99"));
        tried.Add(ModelFallbackSelector.PairKey(ProviderKind.ClaudeCode, "claude-sonnet-4-6"));
        var second = ModelFallbackSelector.Select(new ModelFallbackRequest(
            ProviderKind.ClaudeCode,
            CurrentProfileId: null,
            CurrentModel: "claude-sonnet-4-6",
            FailureCode: "agent_error",
            FailureDetail: "HTTP 503 Service Unavailable: model is overloaded",
            IsReviewStep: false,
            IsSessionFailed: false,
            providers,
            tried,
            _ => WriteCapable,
            NowMs: 10_000));
        Assert.NotNull(second);
        Assert.False(second!.SwitchedProvider);
        Assert.Equal(ProviderKind.ClaudeCode, second.Provider);
        Assert.Equal("claude-opus-4-6", second.Model);

        // Once all Claude models are tried, fall back to Codex's default model.
        tried.Add(ModelFallbackSelector.PairKey(ProviderKind.ClaudeCode, "claude-opus-4-6"));
        var third = ModelFallbackSelector.Select(new ModelFallbackRequest(
            ProviderKind.ClaudeCode,
            CurrentProfileId: null,
            CurrentModel: "claude-opus-4-6",
            FailureCode: "step_failed",
            FailureDetail: "Internal server error (500)",
            IsReviewStep: false,
            IsSessionFailed: false,
            providers,
            tried,
            _ => WriteCapable,
            NowMs: 10_000));
        Assert.NotNull(third);
        Assert.True(third!.SwitchedProvider);
        Assert.Equal(ProviderKind.Codex, third.Provider);
        Assert.Equal("gpt-6.2-sol", third.Model);
        Assert.Null(third.ProfileId);
        Assert.Null(third.Effort);
    }

    [Fact]
    public void Selector_respects_auth_quota_api_key_safety_and_write_vs_review_capabilities()
    {
        var nowMs = 100_000L;
        var providers = new[]
        {
            MakeProvider(ProviderKind.ClaudeCode, authState: AuthState.Expired),
            MakeProvider(
                ProviderKind.Codex,
                authState: AuthState.LoggedIn,
                profiles:
                [
                    new ProfileDto("codex-api", ProviderKind.Codex, "API key", ProfileAuthMode.ApiKey, HasKey: false, DefaultModel: null, IsDefault: true),
                ]),
            MakeProvider(ProviderKind.GeminiCli, authState: AuthState.LoggedIn),
        };

        AgentCapabilities Caps(ProviderKind kind) => kind == ProviderKind.GeminiCli ? ReadOnlyReviewCapable : WriteCapable;

        // Write/code steps must NOT switch to unconfigured API key Codex OR read-only Gemini CLI.
        var forWrite = ModelFallbackSelector.Select(new ModelFallbackRequest(
            ProviderKind.ClaudeCode,
            CurrentProfileId: null,
            CurrentModel: "claude-sonnet-4-6",
            FailureCode: "auth_expired",
            FailureDetail: "OAuth session expired",
            IsReviewStep: false,
            IsSessionFailed: false,
            providers,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Caps,
            nowMs));
        Assert.Null(forWrite);

        // Review steps CAN switch to read-only structured-output-capable Gemini CLI.
        var forReview = ModelFallbackSelector.Select(new ModelFallbackRequest(
            ProviderKind.ClaudeCode,
            CurrentProfileId: null,
            CurrentModel: "claude-sonnet-4-6",
            FailureCode: "auth_expired",
            FailureDetail: "OAuth session expired",
            IsReviewStep: true,
            IsSessionFailed: false,
            providers,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Caps,
            nowMs));
        Assert.NotNull(forReview);
        Assert.True(forReview!.SwitchedProvider);
        Assert.Equal(ProviderKind.GeminiCli, forReview.Provider);
        Assert.Equal("gemini-2.5-pro", forReview.Model);

        // A provider whose subscription quota is currently limited until a future reset time is skipped.
        var limitedCodex = MakeProvider(
            ProviderKind.Codex,
            authState: AuthState.LoggedIn,
            quota: new ProviderQuotaDto([], Limited: true, ResetsAt: nowMs + 60_000, UsingOverage: false, Plan: "plus", UpdatedAt: nowMs));
        var whenQuotaLimited = ModelFallbackSelector.Select(new ModelFallbackRequest(
            ProviderKind.ClaudeCode,
            CurrentProfileId: null,
            CurrentModel: "claude-sonnet-4-6",
            FailureCode: "rate_limited",
            FailureDetail: "Usage limit reached",
            IsReviewStep: false,
            IsSessionFailed: false,
            [MakeProvider(ProviderKind.ClaudeCode), limitedCodex],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            _ => WriteCapable,
            nowMs));
        Assert.Null(whenQuotaLimited);
    }

    [Theory]
    [InlineData("start_failed", "The agent could not start", true)]
    [InlineData("not_installed", "Claude Code is not installed", true)]
    [InlineData("approval_mode_failed", "Could not apply approval mode", false)]
    [InlineData("branch_changed", "Workspace is on main", true)]
    [InlineData("ticket_busy", "Another session is active", false)]
    [InlineData("cancelled", "Stopped by user", true)]
    [InlineData("invalidStructuredOutput", "Schema mismatch", false)]
    public void Selector_never_switches_on_excluded_non_fallback_codes(string code, string detail, bool isSessionFailed)
    {
        Assert.Equal(FallbackTrigger.None, ModelFallbackSelector.ClassifyFailure(code, detail, isSessionFailed));
        var result = ModelFallbackSelector.Select(new ModelFallbackRequest(
            ProviderKind.ClaudeCode,
            CurrentProfileId: null,
            CurrentModel: "claude-sonnet-4-6",
            FailureCode: code,
            FailureDetail: detail,
            IsReviewStep: false,
            IsSessionFailed: isSessionFailed,
            [MakeProvider(ProviderKind.ClaudeCode), MakeProvider(ProviderKind.Codex)],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            _ => WriteCapable,
            NowMs: 10_000));
        Assert.Null(result);
    }

    private sealed class ListInterceptingProviderRegistry(ProviderService inner, Action onList) : IProviderRegistry
    {
        public async Task<IReadOnlyList<ProviderStatusDto>> ListAsync(CancellationToken ct = default)
        {
            var result = await inner.ListAsync(ct).ConfigureAwait(false);
            onList();
            return result;
        }

        public Task<ProviderStatusDto> RefreshAsync(ProviderKind kind, CancellationToken ct = default) => inner.RefreshAsync(kind, ct);

        public Task<ResolvedProfile> ResolveAsync(ProviderKind kind, string? profileId, CancellationToken ct = default) =>
            inner.ResolveAsync(kind, profileId, ct);

        public Task MarkAuthExpiredAsync(ProviderKind kind, string detail, CancellationToken ct = default) =>
            inner.MarkAuthExpiredAsync(kind, detail, ct);

        public Task<ProviderStatusDto> CheckAuthAsync(ProviderKind kind, CancellationToken ct = default) =>
            inner.CheckAuthAsync(kind, ct);

        public Task MarkAuthConfirmedAsync(ProviderKind kind, CancellationToken ct = default) =>
            inner.MarkAuthConfirmedAsync(kind, ct);

        public Task ReportQuotaAsync(ProviderKind kind, ProviderQuotaDto quota, CancellationToken ct = default) =>
            inner.ReportQuotaAsync(kind, quota, ct);
    }

    [Fact]
    public async Task Model_specific_error_switches_to_another_model_on_same_provider_and_succeeds()
    {
        FakeAgent? claudeRef = null;
        string? initialModelRef = null;
        var swapped = 0;

        await using var env = await SessionsTests.SetupAsync(
            description: WorkflowTests.WithAc,
            configure: services =>
            {
                services.AddSingleton<IProviderRegistry>(sp => new ListInterceptingProviderRegistry(
                    sp.GetRequiredService<ProviderService>(),
                    () =>
                    {
                        var targetModel = Volatile.Read(ref initialModelRef);
                        if (targetModel is null || claudeRef is null || Volatile.Read(ref swapped) != 0)
                        {
                            return;
                        }

                        var sawFirstAttempt = claudeRef.Log().Any(e =>
                            e["args"]!.AsArray().Any(a => string.Equals(a?.GetValue<string>(), targetModel, StringComparison.Ordinal)));
                        if (sawFirstAttempt && Interlocked.Exchange(ref swapped, 1) == 0)
                        {
                            WorkflowTests.Script(claudeRef, new
                            {
                                match = "Current step: Explain.",
                                structured = new
                                {
                                    summary = "Explained cleanly after switching to fallback Claude model.",
                                    acceptanceCriteria = Array.Empty<string>(),
                                    questions = Array.Empty<string>(),
                                },
                            });
                        }
                    }));
            });
        claudeRef = env.Claude;

        // Discover the exact two advertised Claude models from the live provider catalog.
        var providers = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claudeModels = providers.EnumerateArray()
            .Single(p => p.GetProperty("kind").GetString() == "claudeCode")
            .GetProperty("models")
            .EnumerateArray()
            .Select(m => m.GetProperty("id").GetString()!)
            .ToList();
        Assert.True(claudeModels.Count >= 2, "Expected FakeClaude to expose at least 2 models.");
        var initialModel = claudeModels[0];
        var fallbackModel = claudeModels[1];

        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            events = new object[]
            {
                new
                {
                    type = "system",
                    subtype = "init",
                    session_id = "model-err-1",
                    model = initialModel,
                    apiKeySource = "none",
                },
                new
                {
                    type = "result",
                    subtype = "error",
                    is_error = true,
                    error = "model_not_found",
                    session_id = "model-err-1",
                    result = $"Model '{initialModel}' is currently unavailable (503).",
                },
            },
        });

        Volatile.Write(ref initialModelRef, initialModel);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
            codeModel = initialModel,
            codeEffort = "high",
        });

        var settled = await WorkflowTests.WaitAsync(env, "explain/idle");
        Assert.Equal("claudeCode", settled.GetProperty("codeProvider").GetString());
        Assert.Equal(fallbackModel, settled.GetProperty("codeModel").GetString());
        Assert.Equal(JsonValueKind.Null, settled.GetProperty("codeEffort").ValueKind);
        Assert.Equal("Explained cleanly after switching to fallback Claude model.", settled.GetProperty("explain").GetProperty("summary").GetString());

        var explainRuns = settled.GetProperty("steps").EnumerateArray()
            .Where(s => s.GetProperty("step").GetString() == "explain")
            .OrderBy(s => s.GetProperty("attempt").GetInt32())
            .ToList();
        Assert.Equal(2, explainRuns.Count);
        Assert.Equal("model_fallback", explainRuns[0].GetProperty("outcomeCode").GetString());
        Assert.Contains("Auto-switched from Claude Code", explainRuns[0].GetProperty("outcomeDetail").GetString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(fallbackModel, explainRuns[1].GetProperty("note").GetString() ?? string.Empty, StringComparison.Ordinal);

        // Zero Blocked transitions were emitted during the in-place model fallback.
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using (var conn = await db.OpenReadAsync(TestContext.Current.CancellationToken))
        {
            var blockedTransitions = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM workflow_transitions WHERE ticket_id = @ticketId AND to_substate = 'blocked'",
                new
                {
                    ticketId = env.Tickets[0],
                });
            Assert.Equal(0, blockedTransitions);
        }

        // Verify the second Claude spawn actually received the fallback model on its CLI command line.
        Assert.Contains(env.Claude.Log(), entry =>
        {
            var args = entry["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
            var idx = args.IndexOf("--model");
            return idx >= 0 && idx + 1 < args.Count && args[idx + 1] == fallbackModel;
        });
    }

    [Theory]
    [InlineData("rate_limited")]
    [InlineData("unrefreshable_auth")]
    [InlineData("process_exited")]
    public async Task Provider_wide_failure_switches_from_claude_to_codex_updates_workflow_and_succeeds(string failureKind)
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);

        if (failureKind == "rate_limited")
        {
            var rateLimitEvents = JsonElement.Parse(
                await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code-2.1.346-rate-limit.json")));
            WorkflowTests.Script(env.Claude, new
            {
                match = "Current step: Explain.",
                events = rateLimitEvents,
            });
        }
        else if (failureKind == "unrefreshable_auth")
        {
            WorkflowTests.Script(env.Claude, new
            {
                match = "Current step: Explain.",
                events = new object[]
                {
                    new
                    {
                        type = "system",
                        subtype = "init",
                        session_id = "unrefreshable-fallback-1",
                        apiKeySource = "none",
                    },
                    new
                    {
                        type = "result",
                        subtype = "success",
                        is_error = true,
                        error = "authentication_failed",
                        api_error_status = 401,
                        api_error_type = "authentication_error",
                        session_id = "unrefreshable-fallback-1",
                        result = "OAuth session expired and could not be refreshed. Please log in again.",
                    },
                },
            });
        }
        else
        {
            WorkflowTests.Script(env.Claude, new
            {
                match = "Current step: Explain.",
                stderr = "Upstream provider connection reset",
                exitCode = 1,
            });
        }

        WorkflowTests.Script(env.Codex, new
        {
            match = "Current step: Explain.",
            structured = new
            {
                summary = $"Codex recovered after {failureKind}.",
                acceptanceCriteria = Array.Empty<string>(),
                questions = Array.Empty<string>(),
            },
        });

        await WorkflowTests.StartAsync(env);
        var settled = await WorkflowTests.WaitAsync(env, "explain/idle");

        Assert.Equal("codex", settled.GetProperty("codeProvider").GetString());
        Assert.Equal("gpt-6.2-sol", settled.GetProperty("codeModel").GetString());
        Assert.Equal(JsonValueKind.Null, settled.GetProperty("codeEffort").ValueKind);
        Assert.Equal($"Codex recovered after {failureKind}.", settled.GetProperty("explain").GetProperty("summary").GetString());

        var explainRuns = settled.GetProperty("steps").EnumerateArray()
            .Where(s => s.GetProperty("step").GetString() == "explain")
            .OrderBy(s => s.GetProperty("attempt").GetInt32())
            .ToList();
        Assert.Equal(2, explainRuns.Count);
        Assert.Equal("failed", explainRuns[0].GetProperty("status").GetString());
        Assert.Equal("model_fallback", explainRuns[0].GetProperty("outcomeCode").GetString());
        Assert.Contains("Auto-switched from Claude Code", explainRuns[0].GetProperty("outcomeDetail").GetString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("to Codex (gpt-6.2-sol)", explainRuns[0].GetProperty("outcomeDetail").GetString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("succeeded", explainRuns[1].GetProperty("status").GetString());

        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using (var conn = await db.OpenReadAsync(TestContext.Current.CancellationToken))
        {
            var blockedTransitions = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM workflow_transitions WHERE ticket_id = @ticketId AND to_substate = 'blocked'",
                new
                {
                    ticketId = env.Tickets[0],
                });
            Assert.Equal(0, blockedTransitions);

            var persistedProvider = await conn.QuerySingleAsync<string>(
                "SELECT code_provider FROM ticket_workflow WHERE ticket_id = @ticketId",
                new
                {
                    ticketId = env.Tickets[0],
                });
            Assert.Equal("codex", persistedProvider);
        }
    }

    [Fact]
    public async Task Bounded_fallback_cap_stops_after_at_most_two_switches_and_blocks_cleanly()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);

        // Claude fails with a model-unavailable error on both of its models, then Codex also fails.
        // Expect: initial Claude model 1 -> switch #1 to Claude model 2 -> switch #2 to Codex -> cap reached -> Blocked (3 runs total).
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            events = new object[]
            {
                new
                {
                    type = "system",
                    subtype = "init",
                    session_id = "cap-claude",
                    apiKeySource = "none",
                },
                new
                {
                    type = "result",
                    subtype = "error",
                    is_error = true,
                    error = "model_not_found",
                    session_id = "cap-claude",
                    result = "Model unavailable (503).",
                },
            },
        });
        WorkflowTests.Script(env.Codex, new
        {
            match = "Current step: Explain.",
            events = new object[]
            {
                new
                {
                    method = "turn/started",
                    @params = new
                    {
                        threadId = "cap-codex",
                        turn = new
                        {
                            id = "turn-1",
                        },
                    },
                },
                new
                {
                    method = "turn/completed",
                    @params = new
                    {
                        threadId = "cap-codex",
                        turn = new
                        {
                            id = "turn-1",
                            status = "failed",
                            error = new
                            {
                                message = "Model unavailable (503).",
                                codexErrorInfo = "serverOverloaded",
                            },
                        },
                    },
                },
            },
        });

        await WorkflowTests.StartAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "explain/blocked");

        // Wait briefly to confirm no 4th attempt is spawned (no infinite loop).
        await Task.Delay(300);
        var wf = await WorkflowTests.GetAsync(env);
        Assert.Equal("blocked", wf.GetProperty("substate").GetString());
        Assert.Equal(WorkflowReasons.StepFailed, blocked.GetProperty("reason").GetString());

        var explainRuns = wf.GetProperty("steps").EnumerateArray()
            .Where(s => s.GetProperty("step").GetString() == "explain")
            .OrderBy(s => s.GetProperty("attempt").GetInt32())
            .ToList();
        Assert.Equal(3, explainRuns.Count);
        Assert.Equal("model_fallback", explainRuns[0].GetProperty("outcomeCode").GetString());
        Assert.Equal("model_fallback", explainRuns[1].GetProperty("outcomeCode").GetString());
        Assert.Equal(WorkflowReasons.StepFailed, explainRuns[2].GetProperty("outcomeCode").GetString());
    }

    [Fact]
    public async Task Single_provider_environment_blocks_cleanly_without_switching_when_no_fallback_is_ready()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        env.Codex.SetState(new
        {
            loggedIn = false,
        });
        await env.Ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/refresh");

        var rateLimitEvents = JsonElement.Parse(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code-2.1.346-rate-limit.json")));
        WorkflowTests.Script(env.Claude, new
        {
            match = "Current step: Explain.",
            events = rateLimitEvents,
        });

        await WorkflowTests.StartAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "explain/blocked");

        Assert.Equal(WorkflowReasons.RateLimited, blocked.GetProperty("reason").GetString());
        Assert.Equal("claudeCode", blocked.GetProperty("codeProvider").GetString());
        var explainRuns = blocked.GetProperty("steps").EnumerateArray()
            .Where(s => s.GetProperty("step").GetString() == "explain")
            .ToList();
        Assert.Single(explainRuns);
    }
}
