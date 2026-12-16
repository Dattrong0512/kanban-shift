# KanbanShift — Implementation Plan

> **Shift tickets into code.** — Local-first agentic development workspace
>
> - Trạng thái: **Draft v1** (2026-12-14) — chưa bắt đầu implementation.
> - Nguồn: [`SPEC.md`](../SPEC.md), đặc biệt **mục 0 — Locked Decisions D1–D31**. Khi plan này mâu thuẫn với SPEC mục 0, SPEC thắng.
> - Danh sách công việc dạng checklist: [`TASKS.md`](../TASKS.md).
> - Platform: **Windows x64 only** (D2).

---

## 0. Tóm tắt

KanbanShift là **một tiến trình .NET duy nhất** (`kanban-shift.exe`, self-contained single-file, win-x64) phục vụ React UI embedded, REST API, SignalR và một MCP endpoint nội bộ trên `127.0.0.1`. Nó:

1. Import ticket từ **Jira Cloud qua Atlassian Remote MCP** (D13), tách Acceptance Criteria xác định (D30).
2. Tạo branch/worktree theo **BeforeTicketStart** (mục 3 SPEC, D29).
3. Điều phối **Claude Code** và **Codex** bằng cách spawn CLI chính thức qua stdio JSON (D4), không chạm token subscription (D5), giới hạn quyền 3 tầng (D15), cấp context qua brief + **MCP Proxy** (D14, D24).
4. Chạy workflow **Explain → Plan → Plan Review → Implement → Testing → Code Review → Done** bằng một state machine duy nhất, với gate xác định dựa trên **4 loại version** (D27) và **Git tree fingerprint** (D6).
5. Hiển thị mọi thứ realtime trong **ticket chat** (D18) và **Changes panel**, cho phép người dùng can thiệp, sửa tay, commit và push ngay trong app (D26).

Phase 2 bổ sung Semantic Memory (Model2Vec local, D22), Ticket Watcher (D23), Version History, Hooks (D25), Skills, MCP servers theo project, Gemini CLI/OpenCode, npm launcher, README.

---

## 1. Architecture decisions

Toàn bộ quyết định thiết kế đã chốt nằm ở SPEC mục 0. Bảng dưới là chỉ mục + các quyết định cấp implementation bổ sung trong plan này (**P-x**).

| # | Quyết định | Tham chiếu |
|---|---|---|
| D1 | Core MVP (Phase 1) / Complete MVP (Phase 2) | SPEC D1 |
| D2 | Windows x64 only | SPEC D2 |
| D4–D5 | CLI chính thức qua stdio; không chạm credential subscription | SPEC D4, D5 |
| D6, D27 | Fingerprint = Git tree hash qua index tạm (copy index thật → `add -A` → `write-tree`, đã xác minh); 4 version độc lập | SPEC D6, D27 |
| D11 | Review structured JSON + approval gate do KanbanShift quyết | SPEC D11 |
| D13–D14 | Atlassian Remote MCP + KanbanShift MCP Proxy | SPEC D13, D14 |
| D21 | Một project .NET, module = thư mục, ranh giới bằng architecture tests | SPEC D21 |
| D31 | Single-file win-x64 không nén/R2R/trim; frontend + fonts embedded; native deps pin + SHA-256; sqlite-vec lazy; smoke test máy sạch trước 0.1 | SPEC D31 |
| **P-1** | **State machine viết tay** dạng bảng transition thuần (pure function `Decide(state, command) → (newState, effects)`), không dùng thư viện Stateless. Lý do: trạng thái được persist trong SQLite, guard phụ thuộc dữ liệu DB (gates), cần test exhaustive và replay; bảng transition dễ review và dễ test hơn. | mục 7 |
| **P-2** | **Một writer connection SQLite** (serialize ghi qua `SemaphoreSlim`), reader dùng connection pool. WAL, `busy_timeout=5000`, `foreign_keys=ON`, `synchronous=NORMAL`. Bảng dùng `STRICT`. | mục 6 |
| **P-3** | **ID = ULID (TEXT)**, thời gian = Unix ms (INTEGER, UTC). JSON columns là `TEXT` có `CHECK(json_valid(...))`. | mục 6 |
| **P-4** | **In-process event bus** dựa trên `System.Threading.Channels`; event "quan trọng" ghi vào `events` + `outbox` **trong cùng transaction** với business state; `OutboxDispatcher` (BackgroundService) phát cho handler idempotent và SignalR. | mục 12 |
| **P-5** | **Persistent job queue** trong SQLite (`jobs`) với `dedupe_key`, `run_after`, lease `locked_until`, exponential backoff; worker pool có bounded concurrency theo `kind`. | mục 6, 9 |
| **P-6** | Dùng **official C# MCP SDK** (`ModelContextProtocol`, `ModelContextProtocol.AspNetCore`) cho cả **client** (Atlassian) và **server** (MCP Proxy `/mcp/agent`). | mục 14 |
| **P-7** | Windows native qua **P/Invoke trực tiếp** (Job Object, Credential Manager `CredWrite/CredRead`, Named Pipe/Mutex có sẵn trong BCL). Không thêm package native bên thứ ba. | mục 2 |
| **P-8** | **Không Native AOT, không trimming** trong Phase 1 (Dapper, SignalR, System.Text.Json reflection). Single-file + self-contained + `IncludeNativeLibrariesForSelfExtract`. | mục 19 |
| **P-9** | Fonts (IBM Plex Sans, JetBrains Mono) **self-host trong bundle**, không tải từ Google Fonts CDN (CSP D12). | mục 17 |
| **P-10** | Frontend không dùng GSAP; motion chỉ bằng CSS transitions/Tailwind (150–200ms), tôn trọng `prefers-reduced-motion`. | mục 17 |

---

## 2. Technology compatibility (compatibility matrix)

| Thành phần | Kỳ vọng | Ghi chú / rủi ro | Kiểm chứng |
|---|---|---|---|
| .NET 11 / C# 15 | GA tháng 11/2026 (STS) | ✅ SDK 11.0.101 / runtime 11.0.1; khóa `global.json`; vòng đời STS → kế hoạch nâng lên LTS kế tiếp (R12) | PoC-Packaging ✅ |
| ASP.NET Core + single-file | Hỗ trợ | ✅ Frontend + fonts embedded qua `ManifestEmbeddedFileProvider`; `dotnet publish` tự build Vite; publish = 1 file; không nén, không R2R, không trim (D31). Dùng `AppContext.BaseDirectory`, cấm `Assembly.Location` (IL3000) | PoC-Packaging ✅ |
| SignalR server + `@microsoft/signalr` client | Hỗ trợ | ✅ WebSockets qua loopback (kết nối 170–230 ms, invoke ~10 ms, UTF-8 OK); cookie auth kiểm ở M1 | PoC-Packaging ✅ |
| Microsoft.Data.Sqlite 11.0.1 + SQLitePCLRaw `e_sqlite3` | Native DLL trong single-file | ✅ SQLite 3.53.4, WAL, FTS5 có sẵn; `IncludeNativeLibrariesForSelfExtract` giải nén `e_sqlite3.dll` vào `%TEMP%\.net\…` (phương án B: tự giải nén vào `%LOCALAPPDATA%` nếu AV/TEMP gây lỗi). ⚠️ FTS5/ICU không gập `đ` → cột `VietFold` (D22) | PoC-Packaging ✅ |
| sqlite-vec 0.1.9 (Phase 2) | Loadable extension | ✅ Embedded → giải nén `%LOCALAPPDATA%\KanbanShift\extensions\sqlite-vec-0.1.9\` + SHA-256; **lazy**, load theo từng connection cần vector, rồi `EnableExtensions(false)` (SQL `load_extension` bị chặn); int8 KNN ~2–3 ms / 5k×256. MIT OR Apache-2.0 | PoC-Packaging ✅ |
| Dapper | Hỗ trợ (reflection) | Không trimming/AOT | — |
| `ModelContextProtocol` C# SDK | Client + server Streamable HTTP | ✅ `ModelContextProtocol.Core` 2.4.1: `ClientOAuthOptions` (DCR + PKCE + `ITokenCache`) chạy với Atlassian ([báo cáo](poc/atlassian-mcp.md)) | PoC-AtlassianMCP |
| Windows Job Object + .NET 11 Process API | P/Invoke (job) + managed (spawn) | ✅ Race đã giải quyết bằng `StartSuspended` → assign → `SafeProcessHandle.Resume()`; `KillOnParentExit`, `InheritedHandles` (API mới .NET 11); `Process.Signal` chỉ có SIGKILL trên Windows → CTRL_BREAK qua `GenerateConsoleCtrlEvent` ([báo cáo](poc/process.md)) | PoC-Process ✅ |
| ~~Monaco Editor, xterm.js~~ | **Không dùng (M6)** | Cả hai chèn `<style>` lúc chạy, không hỗ trợ CSP nonce → buộc `style-src 'unsafe-inline'`. Chọn giữ CSP chặt (D12): diff side-by-side/unified tự render từ patch, output test qua bộ đọc ANSI riêng (màu → token theme) | M6 ✅ |
| Claude Code CLI | stream-json in/out, resume, permission, MCP config | Format thay đổi nhanh → contract tests + version matrix | PoC-Claude |
| Codex CLI | `codex app-server` JSON-RPC | Đánh dấu thử nghiệm ở một số công cụ → kiểm tra ổn định | PoC-Codex |
| Go | **Không dùng** | Chỉ xem xét lại khi có bằng chứng C# không làm được (vd PTY phức tạp) | — |

---

## 3. Vai trò của C# và Go

- **C# (.NET 11):** toàn bộ — host, API, SignalR, workflow, persistence, Git, process management, MCP client/server, provider adapters, verification, review gates, memory (Phase 2), packaging.
- **Go:** **không có trong Phase 1 và Phase 2**. Điều kiện xem xét lại (phải có PoC chứng minh): cần PTY tương tác đầy đủ mà ConPTY P/Invoke không đáp ứng; hoặc cần supervisor ngoài tiến trình mà chính `kanban-shift.exe __supervise` không làm được.
- **TypeScript:** chỉ frontend (build-time) và npm launcher (Phase 2).
- **Python:** chỉ research/benchmark embedding (D22), không bao giờ ở runtime.

---

## 4. Repository structure

```text
kanban-shift/
├── src/KanbanShift/                     # 1 project ASP.NET Core → kanban-shift.exe
│   ├── Program.cs                       # composition root, startup sequence
│   ├── Modules/
│   │   ├── Projects/                    # Add/Switch/Remove project, settings
│   │   ├── Git/                         # branches, upstream, publish, diff, fingerprint, watcher, commit/push
│   │   ├── Tickets/                     # ticket aggregate, snapshots, versions, AC
│   │   ├── IssueTracking/               # IIssueTrackerAdapter, JiraMcpAdapter, AC parser
│   │   ├── Workflows/                   # state machine, gates, retry budgets, BeforeTicketStart
│   │   ├── Verification/                # verification commands, test runs
│   │   ├── Review/                      # review schema, plan/code gates, findings
│   │   ├── Providers/                   # IAgentProvider, ClaudeCode/, Codex/, detection, profiles
│   │   ├── Sessions/                    # agent sessions, queue, leases, approvals, permission policy
│   │   ├── Chat/                        # event normalization, persistence, replay
│   │   ├── Mcp/                         # MCP client hub, Agent MCP Proxy, tool allowlist, cache
│   │   ├── Context/                     # step brief builder (D24)
│   │   ├── Hooks/                       # Phase 1: BeforeTicketStart config; Phase 2: Hook Engine
│   │   └── Settings/                    # global settings, config.json
│   ├── Infrastructure/
│   │   ├── Sqlite/                      # connection factory, writer gate, migrations runner
│   │   ├── Migrations/                  # 0001_init.sql … (EmbeddedResource)
│   │   ├── Events/                      # event bus, event store, outbox dispatcher
│   │   ├── Jobs/                        # persistent job queue + workers
│   │   ├── Processes/                   # Windows Job Object, process registry, stdio streaming, env scrubbing
│   │   ├── Credentials/                 # Windows Credential Manager
│   │   ├── Realtime/                    # SignalR hub, groups, batching
│   │   ├── Security/                    # bootstrap auth, host/origin, antiforgery, CSP, single instance
│   │   ├── Redaction/                   # secret redaction
│   │   └── Windows/                     # P/Invoke declarations
│   └── wwwroot/                         # output build của web/ (gitignored, embedded khi publish)
├── web/                                 # Vite + React + TS + Tailwind + shadcn/ui
│   ├── src/{app,features,components,stores,lib,styles}/
│   └── e2e/                             # Playwright
├── tests/
│   ├── KanbanShift.Tests/               # unit, integration, architecture, security
│   ├── FakeAgent/                       # fake-agent.exe (D20)
│   ├── FakeMcp/                         # fake Atlassian MCP server
│   └── fixtures/{transcripts,repos}/
├── tools/poc/                           # PoC console apps Phase 0 (không ship)
├── docs/{IMPLEMENTATION-PLAN.md, research/, poc/, adr/, screenshots/}
├── assets/brand/                        # logo PNG/SVG, compact icon, favicon
├── .github/workflows/                   # ci.yml, release.yml
├── SPEC.md  TASKS.md  README.md  LICENSE  THIRD_PARTY_NOTICES.md
├── CONTRIBUTING.md  SECURITY.md  AGENTS.md  CLAUDE.md
├── global.json  Directory.Build.props  Directory.Packages.props
└── .gitignore  .gitattributes  .editorconfig  .pre-commit-config.yaml
```

---

## 5. Module boundaries

Quy tắc (D21): nội bộ module là `internal`; mỗi module lộ **một facade** + **events**; không module nào đọc bảng của module khác; architecture tests thực thi.

| Module | Trách nhiệm | Sở hữu bảng | Facade (ví dụ) | Phát event |
|---|---|---|---|---|
| Projects | Project list, recent, settings, verification config owner | `projects`, `repositories`, `verification_commands`, `permission_rules` | `IProjects.Get/List/Add/Remove` | ProjectAdded/Removed |
| Git | Branch, upstream, publish, diff, fingerprint, watcher, commit/push, worktree | `workspaces` | `IGit.ComputeFingerprint`, `CreateWorkspace`, `Commit`, `Push` | GitStatusChanged, GitBranchChanged, GitUpstreamChanged, GitChangesUpdated, FileChanged, FingerprintChanged |
| IssueTracking | Adapter Jira MCP, AC parser | `jira_connections` | `IIssueTracker.Search/Get/Fetch` | — |
| Tickets | Ticket, snapshots, versions, AC IDs | `tickets`, `ticket_snapshots`, `ticket_versions`, `acceptance_criteria`, `ac_revisions` | `ITickets.Import/Refresh/ConfirmAc` | TicketImported, TicketVersionCreated |
| Workflows | State machine, transitions, gates, budgets, plans | `workflow_definitions`, `workflow_runs`, `step_runs`, `workflow_transitions`, `retry_budgets`, `plans` | `IWorkflow.Handle(command)` | TicketStatusChanged, WorkflowStep*, ReworkRequested, VerificationInvalidated |
| Verification | Chạy verification commands | `test_results`, `test_command_results` | `IVerification.Run(stepRun)` | VerificationCompleted |
| Review | Schema, validate, gate evaluation | `review_results`, `review_findings`, `review_ac_results` | `IReview.Evaluate(...)` | ReviewCompleted |
| Providers | Detect, capability, profiles, auth status | `providers`, `provider_profiles` | `IProviderRegistry` | ProviderStatusChanged |
| Sessions | Session lifecycle, queue, lease, approvals, permission | `agent_sessions`, `approval_requests`, `workspace_leases`, `session_queue` | `ISessions.Start/Send/Steer/Interrupt/Resume` | AgentSession*, ApprovalRequested |
| Chat | Normalize, persist, replay | `session_messages`, `session_events`, `tool_calls`, `session_artifacts`, `learning_candidates` | `IChatHistory.Page/Replay` | AgentMessage*, ToolCall* |
| Mcp | Client hub, Agent Proxy, allowlist, cache | `mcp_servers`, `mcp_cache` | `IMcpHub`, proxy endpoint | — |
| Context | Step brief builder | — (artifact qua Chat) | `IBriefBuilder.Build(stepRun)` | — |
| Infrastructure | DB, events, outbox, jobs, processes, credentials, realtime, security | `events`, `outbox`, `jobs`, `execution_logs`, `processes`, `schema_migrations` | — | — |

---

## 6. Database design (SQLite)

Một file `%LOCALAPPDATA%\KanbanShift\data\kanban-shift.db`. Mỗi migration `NNNN_name.sql` embedded, chạy trong transaction lúc khởi động, ghi vào `schema_migrations(version, applied_at, checksum)`; checksum lệch → dừng khởi động với lỗi rõ ràng.

### 6.1 Phase 1 — bảng chính (cột rút gọn)

**Project domain**
- `projects(id, name, repo_path, default_base_branch, worktree_root, settings_json, created_at, last_opened_at, removed_at)`
- `repositories(id, project_id, path, default_remote, in_synced_folder, git_version, detected_at)` — 1:1 với project trong Phase 1.
- `jira_connections(id, scope, project_id, site_url, cloud_id, auth_kind, credential_ref, jira_project_key, ac_source_json, status, last_tested_at)`
- `mcp_servers(id, scope, project_id, kind, url, credential_ref, tool_allowlist_json, enabled)`
- `verification_commands(id, project_id, name, command, cwd, timeout_s, required, sort, approved_at, approved_by)`; `projects.settings_json.verification_config_hash` được tính lại khi thay đổi.
- `permission_rules(id, scope, project_id, ticket_id, kind, pattern, decision, created_at)`

**Tickets**
- `tickets(id, project_id, issue_key, title, type, priority, labels_json, jira_status, column, substate, substate_reason, current_ticket_version, workflow_revision, current_plan_id, workspace_id, git_delivery_status, last_activity_at, created_at)` — `UNIQUE(project_id, issue_key)`.
- `ticket_snapshots(id, ticket_id, fetched_at, jira_updated_at, content_hash, payload_json)`
- `ticket_versions(id, ticket_id, number, snapshot_id, prev_version_id, status, change_summary, created_at)` — `UNIQUE(ticket_id, number)`.
- `acceptance_criteria(id, ticket_id, ac_key, source, created_in_version)` — `ac_key` như `AC-3`, không tái sử dụng.
- `ac_revisions(id, ac_id, ticket_version_id, text, normalized_hash, state, confirmed_at)` — `state ∈ active|modified|removed`.

**Workspaces & Git**
- `workspaces(id, ticket_id, mode, repo_path, path, branch, base_branch, remote, upstream, created_at, last_fingerprint, last_fingerprint_at)`

**Workflow**
- `workflow_definitions(id, name, definition_json, is_default)` — Phase 1 chỉ default.
- `workflow_runs(id, ticket_id, ticket_version, workflow_revision, provider_snapshot_json, status, started_at, ended_at)`
- `step_runs(id, workflow_run_id, ticket_id, step, attempt, ticket_version, workflow_revision, plan_version, status, session_id, brief_artifact_id, outcome_json, started_at, ended_at)` — `status ∈ queued|running|succeeded|failed|blocked|interrupted|aborted|superseded`.
- `workflow_transitions(id, ticket_id, from_column, from_substate, to_column, to_substate, cause, actor, workflow_revision, at)`
- `retry_budgets(ticket_id, workflow_revision, plan_review, testing, code_review, implementation, PRIMARY KEY(ticket_id, workflow_revision))`
- `plans(id, ticket_id, ticket_version, version, markdown, ac_mapping_json, hash, status, created_by, approved_at)` — approved = immutable (trigger chặn UPDATE).
- `test_results(id, step_run_id, ticket_version, workflow_revision, fingerprint_start, fingerprint_end, verification_config_hash, status, started_at, ended_at)`
- `test_command_results(id, test_result_id, command_id, exit_code, duration_ms, output_artifact_id, timed_out)`
- `review_results(id, step_run_id, kind, ticket_version, workflow_revision, plan_version, fingerprint_start, fingerprint_end, tested_fingerprint, raw_artifact_id, ai_verdict, effective_verdict, status, created_at)` — `status ∈ valid|invalid|stale|blocked`.
- `review_findings(id, review_result_id, finding_key, severity, file, line, title, detail, resolution)`
- `review_ac_results(review_result_id, ac_id, status, evidence)`

**Agents & chat**
- `providers(id, kind, executable_path, version, verified_version, detected_at, capabilities_json, auth_status, auth_checked_at)`
- `provider_profiles(id, provider_id, name, auth_mode, credential_ref, default_model, settings_json)` — `auth_mode ∈ subscription|api_key`.
- `agent_sessions(id, ticket_id, step_run_id, profile_id, provider_kind, model, mode, cli_session_id, status, last_seq, usage_json, started_at, ended_at)`
- `session_events(session_id, seq, type, payload_json, at, PRIMARY KEY(session_id, seq))` — event không phải delta (Started/Completed, tool, approval, status, usage, error).
- `session_messages(id, session_id, seq_first, seq_last, role, content_md, status, created_at, completed_at)` — `status ∈ partial|complete`.
- `tool_calls(id, session_id, call_id, name, input_json, status, output_preview, output_artifact_id, started_at, ended_at)`
- `approval_requests(id, session_id, ticket_id, kind, payload_json, status, decision, decision_scope, created_at, resolved_at)`
- `session_artifacts(id, session_id, step_run_id, kind, path, inline_text, size, sha256, created_at)` — brief, raw review, test output, plan export…
- `learning_candidates(id, project_id, ticket_id, step_run_id, ticket_version, type, content, evidence, files_json, status, created_at)` (D22, Phase 1 chỉ lưu).
- `session_queue(id, ticket_id, step_run_id, enqueued_at, priority)` (D17).
- `workspace_leases(workspace_id PRIMARY KEY, holder_kind, holder_id, process_id, acquired_at)`.

**Infrastructure**
- `events(id, type, project_id, ticket_id, session_id, workflow_run_id, payload_json, at)` — event store (audit/recovery).
- `outbox(id, event_id, dispatched_at, attempts, last_error)`
- `jobs(id, kind, payload_json, dedupe_key, status, run_after, attempts, locked_until, last_error, created_at)` — `UNIQUE(dedupe_key) WHERE status IN ('pending','running')`.
- `processes(id, kind, pid, process_start_time, session_id, workspace_id, command_line_redacted, status, started_at, ended_at)` (D9 Process Registry).
- `execution_logs(id, scope, ref_id, level, message, at)`.

### 6.2 Phase 2 — bổ sung

- Memory: `memories`, `memory_versions`, `memory_sources`, `memory_embeddings` (sqlite-vec `vec0` virtual table, kèm `model_id`, `dims`, `quantization`), `memory_fts` (FTS5), `retrieval_logs`.
- Watcher & versions: `ticket_watch_settings`, `ticket_version_changes`, `ticket_version_artifacts`.
- Hooks & skills: `hooks`, `hook_trust`, `hook_runs`, `skills`, `skill_assignments`.

### 6.3 Chỉ mục & đồng thời
- Index theo truy vấn nóng: `tickets(project_id, column)`, `session_events(session_id, seq)`, `session_messages(session_id, created_at DESC)`, `jobs(status, run_after)`, `step_runs(ticket_id, started_at DESC)`.
- Mọi lệnh workflow chạy trong **một transaction ghi** (state + transitions + events + outbox), tuần tự hóa qua writer gate (P-2). Kiểm tra optimistic bằng `workflow_revision` khi xử lý completion event.

---

## 7. Workflow state machine

### 7.1 Trạng thái

Ticket state = `(column, substate)`.

- **Columns:** `Backlog`, `Explain`, `Plan`, `PlanReview`, `Implement`, `Testing`, `CodeReview`, `Done`.
- **Substates:** `Idle`, `Queued`, `Running`, `AwaitingApproval` (approval request của agent), `AwaitingUser(reason)`, `Blocked(reason)`, `Interrupted`.
- `AwaitingUser` reasons: `ConfirmAc`, `ManualChanges`, `JiraChangeReview`, `ConfirmScopeChange`, `RetryLimitReached`…
- `Blocked` reasons: `NoVerificationCommands`, `VerificationError`, `InvalidStructuredOutput`, `ProviderUnavailable`, `ReadOnlyUnsupported`, `HookFailed`, `RetryBudgetExhausted`…

```mermaid
stateDiagram-v2
    [*] --> Backlog
    Backlog --> Explain: Start (BeforeTicketStart confirmed)
    Explain --> Explain: AC missing → AwaitingUser(ConfirmAc)
    Explain --> Plan: AC confirmed
    Plan --> PlanReview: plan produced
    PlanReview --> Plan: changes_requested / gate fail
    PlanReview --> Implement: plan gate pass
    Implement --> Testing: implementation done
    Testing --> Implement: tests failed
    Testing --> CodeReview: tests passed (fingerprint stable)
    CodeReview --> Implement: changes_requested / gate fail
    CodeReview --> Done: final gate pass
    Done --> Testing: manual changes → AwaitingUser(ManualChanges)
    Done --> Implement: user Change code
    Done --> Plan: user Change scope / Jira requirement change
```

### 7.2 Commands (đầu vào duy nhất của state machine)

- **Người dùng:** `StartTicket`, `ConfirmAc`, `ApprovePlanEdit`, `SendChat(mode)`, `RequestRework(code|scope)`, `DragTo(column)`, `RunTests`, `Retry`, `Resume`, `RestartStep`, `Cancel`, `Pause`, `ApproveAndImplement`, `ResolveApproval`.
- **Hệ thống:** `StepCompleted(stepRunId, outcome, recordedRevision)`, `FingerprintChanged`, `TicketVersionCreated`, `SessionInterrupted`, `QueueSlotAvailable`.

`Decide(state, command, context) → (newState, effects[])` là **pure function**; `context` chứa dữ liệu gate đã đọc từ DB. Effects (StartSession, RunVerification, InvalidateResults, BumpRevision, EnqueueStep, EmitEvent…) được thực thi sau khi transaction commit, qua outbox.

### 7.3 Luật chính (tóm tắt từ D7, D8, D10, D11, D16, D17, D27, D30)

| Từ | Sự kiện | Tới | Ghi chú |
|---|---|---|---|
| Backlog | `StartTicket` | Explain/Queued→Running | Chỉ sau khi BeforeTicketStart xác nhận; tạo workspace |
| Explain | completed, Jira có AC | Plan | AC lấy xác định (D30) |
| Explain | completed, thiếu AC | Explain/AwaitingUser(ConfirmAc) | Agent đề xuất AC; người dùng xác nhận |
| Plan | completed | PlanReview | Plan lưu SQLite, version + hash (D16) |
| PlanReview | gate pass | Implement | Gate D11 |
| PlanReview | changes_requested / gate fail | Plan | Tiêu 1 budget plan_review |
| Implement | completed | Testing | Không bao giờ thẳng CodeReview |
| Testing | passed & fingerprint_start = fingerprint_end | CodeReview | |
| Testing | failed | Implement | Tiêu budget testing + implementation |
| Testing | không có lệnh / lỗi chạy / timeout | Testing/Blocked | Không bao giờ pass giả |
| CodeReview | final gate pass | Done | Gate đầy đủ D27 |
| CodeReview | changes_requested / gate fail | Implement | Tiêu budget code_review + implementation |
| Bất kỳ (Testing/CodeReview/Done), không session ghi | `FingerprintChanged` | Testing/AwaitingUser(ManualChanges) | Invalidate test/review (D7) |
| Bất kỳ | `RequestRework(code)` | Implement | **Bump revision**; nếu đang Implement → steer |
| Bất kỳ | `RequestRework(scope)` | Plan | **Bump revision** |
| Bất kỳ | `DragTo(cột trước)` | cột đó | **Bump revision**; hủy/interrupt session đang chạy (chờ xác nhận dừng) |
| Bất kỳ | `DragTo(cột sau)` | — | Chỉ cho phép nếu gate của bước đó đã thỏa; **không bypass Testing/CodeReview** |
| Bất kỳ | `DragTo(Testing)` từ AwaitingUser(ManualChanges) | Testing/Running | = xác nhận "đã sửa xong" |
| Bất kỳ | budget hết | …/Blocked(RetryBudgetExhausted) | |
| Bất kỳ | `StepCompleted` với `recordedRevision ≠ workflow_revision` | không đổi | step run → `Superseded` |

### 7.4 Final gate (trước Done) — D11 + D27
Tất cả phải đúng: AI verdict `approved`; không finding `blocker|major`; mọi AC active = `met`; required verification passed; `workflow_revision` của test run và review run = hiện tại; `ticket_version` review = hiện tại; `plan_version` review = plan approved hiện tại; fingerprint hiện tại = fingerprint test passed = fingerprint lúc review (đầu và cuối); `verification_config_hash` không đổi; không có pending rework hay writer lease khác. Gate được **đánh giá lại ngay trước khi ghi transition** trong cùng transaction.

---

## 8. Agent provider abstraction

```csharp
public interface IAgentProvider
{
    ProviderDescriptor Descriptor { get; }               // kind, display name, auth methods, models, capabilities
    Task<ProviderDetection> DetectAsync(CancellationToken ct);   // path, version, verified?, auth status
    Task<IAgentSession> StartAsync(AgentSessionSpec spec, CancellationToken ct);
    Task<IAgentSession> ResumeAsync(AgentSessionSpec spec, string cliSessionId, CancellationToken ct);
    AuthCommands GetAuthCommands();                      // login/status/logout lệnh chính thức (D5)
}

public interface IAgentSession : IAsyncDisposable
{
    string? CliSessionId { get; }
    IAsyncEnumerable<AgentEvent> Events { get; }         // normalized (D18)
    Task SendAsync(UserTurn turn, CancellationToken ct);
    Task<SteerResult> SteerAsync(UserTurn turn, CancellationToken ct);   // NotSupported → caller queues/interrupts
    Task InterruptAsync(CancellationToken ct);
    Task ResolveApprovalAsync(string requestId, ApprovalDecision d, CancellationToken ct);
}

public sealed record AgentCapabilities(
    bool Streaming, SteeringMode LiveSteering /* None | Queued | Inject */, bool Resume, bool Interrupt,
    bool ReadOnlyMode, bool NativeStructuredOutput, bool ApprovalRequests,
    bool McpConfigInjection, bool StrictMcpConfig, bool UsageReporting, bool QuotaReporting,
    IReadOnlyList<AuthMethod> AuthMethods, IReadOnlyList<ModelInfo> Models);

public sealed record AgentSessionSpec(
    string WorkspacePath, AgentMode Mode,                // Ask(read-only) | Write | Review(read-only)
    string Model, ProviderProfile Profile,
    string Brief, string? OutputJsonSchema,
    PermissionPolicy Permissions,                        // D15 → map sang flags CLI
    McpProxyBinding Mcp);                                // URL + session bearer token (D14)
```

- **ClaudeCodeProvider (đã xác minh ở [PoC-Claude](poc/claude-code.md)):** cờ mặc định theo SPEC D4; write steps thêm `--permission-mode manual --permission-prompts host --permission-prompt-tool stdio --allowedTools … --disallowedTools …`; read-only steps dùng `--tools Read,Grep,Glob --permission-mode dontAsk --permission-prompts none` (không plan mode); structured output qua `--json-schema`; `initialize` control request cho models/capabilities; `interrupt` control request (~50ms); quota từ `rate_limit_event`. Capability: `LiveSteering = Queued`, `ReadOnlyMode = true`, `NativeStructuredOutput = true`, `ApprovalRequests = true`, `StrictMcpConfig = true`, `QuotaReporting = true`.
- **CodexProvider (đã xác minh ở [PoC-Codex](poc/codex.md)):** spawn `codex.exe app-server` native với `CODEX_HOME=%LOCALAPPDATA%\KanbanShift\providers\codex` (config.toml do KanbanShift sinh: `notify = []`, `[windows] sandbox = "unelevated"`, MCP proxy); `initialize`/`initialized` → `model/list` + `account/read` + `account/rateLimits/read` + `windowsSandbox/readiness` (khác `ready` → ReadOnlyMode=false → Blocked); `thread/start {cwd, model tường minh, sandbox, approvalPolicy}` → `turn/start {input, effort, outputSchema}`; `turn/steer`, `turn/interrupt`, `thread/resume`; approvals qua `item/*/requestApproval`. Capability: `LiveSteering = Inject`, `NativeStructuredOutput = true`, `ApprovalRequests = true`, `QuotaReporting = true`, `ReadOnlyMode` = theo sandbox readiness.
- **Không giả lập capability:** `LiveSteering=Queued` → composer có Send (queue) và Stop & send (interrupt rồi gửi); `None` → queue tới hết session hoặc interrupt+resume; nếu `ReadOnlyMode=false` → Review/Ask bị **Blocked(ReadOnlyUnsupported)**.
- **Snapshot khi workflow bắt đầu:** `workflow_runs.provider_snapshot_json` lưu Code/Review provider, profile, model; các step sau dùng snapshot, không đọc lại top-bar selection.
- **Env allowlist (D4):** env con chỉ gồm biến trong allowlist + inject tường minh (không blacklist — `ANTHROPIC_AUTH_TOKEN` thắng OAuth mà không lộ qua `apiKeySource`); API Key profile inject đúng một key từ Credential Manager; sau `system/init` kiểm `apiKeySource` khớp profile, sai → hủy session.
- **Version matrix:** `providers.verified_version`; phiên bản chưa kiểm chứng → cảnh báo, không chặn (D20).

---

## 9. Session management & process supervision

- **Lifecycle:** `Queued → Starting → Running ⇄ AwaitingApproval → Completed | Failed | Cancelled | Interrupted`.
- **Concurrency (D17):** global semaphore 3 agent session, 1 verification run (cấu hình được); FIFO `session_queue` persistent + "Run next"; **mỗi ticket ≤ 1 session hoạt động**; **writer lease** mỗi workspace; **repo lock** cho Local Branch.
- **Process Manager (Windows):**
  - Toàn bộ `kanban-shift.exe` tự gán vào một **app-level Job Object** với `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` lúc khởi động → mọi process con/cháu kế thừa job → app chết thì OS dọn sạch (giải quyết race của gán-sau-khi-start).
  - Mỗi session/verification/hook có thêm **nested job** riêng để kill nguyên cây khi Cancel. **Đã chốt (PoC-Process):** `ProcessStartInfo { StartSuspended = true, KillOnParentExit = true, InheritedHandles = [] }` → `Process.Start` → `AssignProcessToJobObject` (lỗi → kill) → `SafeProcessHandle.Resume()`. Danh sách PID trong job lấy bằng `QueryInformationJobObject` để ghi registry.
  - Graceful cancel: agent → interrupt theo giao thức (stdin/JSON-RPC); verification/hook → spawn với `CreateNewProcessGroup = true`, cancel bằng `GenerateConsoleCtrlEvent(CTRL_BREAK)` (cần chung console; không có console → bỏ bước mềm); sau grace period → `TerminateJobObject`.
  - Async stdio: `PipeReader` + `Channel<T>`; stderr được redact và lưu log.
  - **Process Registry** (`processes`): `(pid, creation_time FILETIME, kind, owner_id)`; khởi động lại → khớp cả hai → kill cây; creation time lệch → PID tái sử dụng, **không kill**; process không còn → xóa entry.
- **Crash recovery (D9):** jobs nội bộ chạy tiếp; session `Running` → `Interrupted`; test run dở → `Aborted`; message dở giữ `partial`; lease thu hồi; **không tự resume**.

---

## 10. Chat architecture

- **Pipeline:** CLI stdout → Provider parser → `AgentEvent` chuẩn hóa (D18) → `SessionEventProcessor` (gán `seq`, redact, gom delta, ghi SQLite theo nhịp 1s/4KB, tạo tool_calls/approvals) → `RealtimeBatcher` (~50ms) → SignalR group `ticket:{id}`; event tóm tắt → group `project:{id}`.
- **Ring buffer** in-memory theo session (vd 2.000 event gần nhất) phục vụ replay `afterSeq`.
- **Frontend:**
  - `useChatStore` (Zustand) theo `sessionId`: message list (virtualized, phân trang ngược), streaming buffer, tool call states.
  - `useBoardStore`: chỉ summary (column, substate, badges, queue position) → board không re-render khi streaming.
  - TanStack Query cho REST (ticket detail, history pages, diff).
  - Markdown: `react-markdown` + sanitize (không raw HTML) + syntax highlighting (Shiki/Prism bundle local).
  - Composer: mode selector **Ask / Change code / Change scope** (D8), `Tab` để đổi mode, `Ctrl+Enter` gửi.
  - Components: MessageBubble, ToolCallCard (collapsible, status icon), TerminalOutput (xterm.js read-only), FileChangeCard + inline diff (Monaco diff, lazy), ApprovalCard (Allow once/ticket/project/Deny), FindingsList (D11), StepDivider (workflow step + provider/model chip), UsageBadge, Banner (Interrupted, Manual changes, Jira change).
  - Scroll position lưu theo ticket (sessionStorage key không chứa dữ liệu nhạy cảm).

---

## 11. API design (REST)

Quy ước: prefix `/api/v1`; JSON; lỗi theo `application/problem+json`; **mutation chỉ dùng POST/PUT/PATCH/DELETE** + antiforgery header + Origin check (D12); lệnh workflow nhận `Idempotency-Key`.

| Nhóm | Endpoint (rút gọn) |
|---|---|
| Auth | `POST /auth/exchange` (bootstrap token → cookie), `GET /auth/antiforgery` |
| System | `GET /system/status` (runtime, jobs, active agents, DB), `GET /system/health` |
| Projects | `GET/POST /projects`, `DELETE /projects/{id}`, `POST /projects/{id}/open`, `GET/PUT /projects/{id}/settings` |
| Verification | `GET/PUT /projects/{id}/verification-commands`, `POST …/verification-commands/suggest` |
| Permissions | `GET/PUT /projects/{id}/permission-rules` |
| Git | `GET /projects/{id}/git/branches`, `POST …/git/fetch`, `POST …/git/switch`, `POST …/git/publish` (preview + confirm), `GET /workspaces/{id}/status`, `GET /workspaces/{id}/diff?mode=current\|base&base=main`, `GET /workspaces/{id}/diff/file?path=`, `POST /workspaces/{id}/commit`, `POST /workspaces/{id}/push`, `POST /workspaces/{id}/open?target=ide\|explorer\|terminal`, `DELETE /workspaces/{id}` (guarded) |
| Jira / MCP | `GET/PUT /projects/{id}/jira`, `POST …/jira/test`, `POST …/jira/oauth/start`, `GET …/jira/fields`, `GET …/jira/search?jql=&cursor=`, `POST …/jira/import`, `POST /tickets/{id}/refresh` |
| Tickets | `GET /projects/{id}/tickets` (board summary), `GET /tickets/{id}`, `GET /tickets/{id}/acceptance-criteria`, `POST /tickets/{id}/acceptance-criteria/confirm` |
| BeforeTicketStart | `POST /tickets/{id}/start/preview` (branch name, path, git commands, collisions, dirty check), `POST /tickets/{id}/start` |
| Workflow | `POST /tickets/{id}/commands` (`{type: RequestRework\|DragTo\|RunTests\|Retry\|Resume\|RestartStep\|Cancel\|Pause\|ApproveAndImplement, …}`), `GET /tickets/{id}/runs`, `GET /step-runs/{id}` |
| Plans | `GET /tickets/{id}/plans`, `GET /plans/{id}`, `POST /tickets/{id}/plans` (user edit → version mới), `POST /plans/{id}/export` |
| Sessions / Chat | `GET /tickets/{id}/sessions`, `GET /sessions/{id}/messages?before=&limit=`, `GET /sessions/{id}/events?afterSeq=`, `POST /tickets/{id}/chat` (`{mode, text}`), `POST /approvals/{id}/resolve` |
| Results | `GET /tickets/{id}/test-results`, `GET /tickets/{id}/review-results`, `PATCH /findings/{id}` (resolution tracking only) |
| Providers | `GET /providers`, `POST /providers/detect`, `GET/POST/PUT/DELETE /provider-profiles`, `POST /providers/{kind}/login` (mở terminal lệnh chính thức), `POST /providers/{kind}/logout`, `GET /providers/{kind}/status` |
| Settings | `GET/PUT /settings` |
| Agent MCP Proxy | `POST /mcp/agent` (Streamable HTTP, bearer token theo session — **không** dùng cookie) |

---

## 12. Event contracts

### 12.1 Envelope (internal + SignalR)

```json
{
  "id": "01JF…",               // ULID
  "type": "TicketStatusChanged",
  "at": 1765700000000,
  "projectId": "…",
  "ticketId": "…",             // khi có
  "sessionId": "…",            // khi có
  "workflowRunId": "…",        // khi có
  "seq": 128,                  // chỉ event thuộc session
  "payload": { }
}
```

SignalR hub `/hubs/app`. Client → server: `SubscribeProject(projectId)`, `SubscribeTicket(ticketId, afterSeq: {sessionId: seq})`, `Unsubscribe…`. Server → client: `events(envelope[])` (batch).

### 12.2 Danh mục event & group

| Event | Group | Payload chính |
|---|---|---|
| AgentMessageDelta | ticket | messageId, textDelta |
| AgentMessageCompleted | ticket | messageId, contentMd, partial=false |
| ToolCallStarted / ToolCallCompleted | ticket | callId, name, input (redacted), status, outputPreview, artifactId |
| TerminalOutput | ticket | sourceId (tool/verification), chunk |
| ApprovalRequested | ticket + project (badge) | requestId, kind, summary |
| AgentSessionStarted / Completed / Failed | ticket + project | session summary, provider, model, usage |
| TicketStatusChanged | project + ticket | column, substate, reason, workflowRevision, queuePosition |
| WorkflowStepStarted / Completed / Failed | ticket + project | stepRunId, step, attempt, outcome |
| ReviewCompleted | ticket + project | reviewResultId, effectiveVerdict, counts by severity |
| ReworkRequested | ticket + project | cause, toColumn, newRevision |
| VerificationInvalidated | ticket + project | reason (fingerprint/revision/config), invalidated ids |
| FileChanged / GitChangesUpdated | ticket (workspace đang xem) | files summary, fingerprint |
| GitStatusChanged / GitBranchChanged / GitUpstreamChanged | project | branch, ahead/behind, dirty, upstream |
| ProviderStatusChanged | global | kind, auth status, version |
| SystemStatus | global | active agents, queue length, jobs, DB status |
| *(Phase 2)* MemoryProcessingCompleted, TicketCheckStarted/Completed, TicketChangeDetected, TicketVersionCreated/Completed/Failed, TicketReworkRequested, TicketWatcherStatusChanged | project/ticket | — |

Event có giá trị audit/recovery (status change, step, review, verification, rework, approval) đi qua **events + outbox**; delta/terminal output chỉ qua realtime batcher.

---

## 13. Project selector, Git branch switching, upstream publishing, diff, workspace safety

- **Project selector (top bar):** Add (folder picker native qua endpoint mở dialog hoặc nhập path; kiểm tra `git rev-parse`; cảnh báo OneDrive/Dropbox — D29), Switch, Remove (chặn nếu có execution, yêu cầu dừng an toàn; không xóa source).
- **Branch dropdown:** local/remote branches, upstream, ahead/behind (theo lần fetch gần nhất), dirty, detached HEAD; Refresh = `git fetch` theo yêu cầu (không polling). Chọn remote branch → tạo local tracking sau xác nhận. **Không đổi branch dưới agent đang chạy**; kiểm tra dirty tree, branch đang checkout ở worktree khác → đề xuất mở worktree đó.
- **Publish Branch:** preview remote/branch/lệnh `git push -u <remote> <branch>`; kiểm tra remote collision và secret scan nhanh trên diff sắp push; không force.
- **Diff:** mode *Current Branch* (HEAD ↔ working tree: staged/unstaged + untracked riêng) và *Base* (merge-base(base, HEAD) ↔ working tree). Base ref hiển thị rõ; không tự fetch. Giới hạn: file > 1MB hoặc > 5.000 dòng → chỉ thống kê; bỏ qua binary/generated/ignored.
- **Watcher:** `FileSystemWatcher` theo workspace (debounce ~500ms, bỏ `.git/objects`, ignored dirs) + theo dõi `.git/HEAD`, `.git/index`, refs → tính lại status/diff và fingerprint (D6) có debounce.
- **Commit/Push (D26):** Commit dialog (file picker, message template, chạy pre-commit hook của repo), Push thường; trạng thái `Uncommitted/Committed/Pushed` trên card.
- **Workspace safety:** không auto stash/reset/discard/delete; Remove worktree thủ công có guard; `core.longpaths=true` cục bộ (D29).

---

## 14. Jira / Atlassian MCP & Agent MCP Proxy

- **McpHub:** quản lý kết nối Streamable HTTP tới `https://mcp.atlassian.com/v2/mcp` (OAuth 2.1 qua browser — redirect về `http://127.0.0.1:<port>/oauth/callback`; hoặc API token nếu org cho phép), token **và DCR client** trong Credential Manager (`ITokenCache`), refresh do SDK/KanbanShift xử lý; **một `McpClient` dùng lâu dài cho mỗi site** + token bucket chung đọc `X-Ratelimit-*` (đã xác minh — [báo cáo](poc/atlassian-mcp.md)) — **chỉ** cho credential Atlassian của KanbanShift (khác D5 vốn nói về subscription của AI provider).
- **JiraMcpAdapter:** `searchJiraIssuesUsingJql` (`nextPageToken`), `getJiraIssue` view `evidence` + `fields` tường minh (custom field ánh xạ tên → id), `listJiraIssueComments`, `executeRead listJiraIssueChangelogs`; batch `key in (...) AND updated >= …` (**đã xác minh**); field vắng mặt = rỗng; `updated` chỉ chính xác đến phút nên watermark lùi 1 phút và khử trùng lặp bằng hash nội dung; map `{statusCode}` → `JiraError`; rate-limit/backoff; cache TTL + invalidation theo hash nội dung.
- **AC parser (D30):** custom field hoặc heading; bullet/checklist/numbered/Given-When-Then; normalize + hash; matching qua versions.
- **ADF/HTML → Markdown** sanitize; nội dung lưu như untrusted.
- **Agent MCP Proxy (D14):** endpoint `/mcp/agent` dùng `ModelContextProtocol.AspNetCore`; bearer token ngẫu nhiên theo session (in-memory, hết hạn khi session kết thúc); tool công bố = allowlist read-only của Atlassian **theo tên tool và tên operation `executeRead`** (luôn ẩn `discover`, `executeWrite`, `executeDestructive`, `search`; tool mới mặc định bị chặn; ép view `compact`/`evidence`, cắt output) + tool nội bộ `kanbanshift_get_ticket_context`, `kanbanshift_get_plan`, `kanbanshift_get_findings`, `kanbanshift_get_test_output`; mọi call log + redact + cache + source reference; **không có write tool**.
- Jira/Confluence chỉ đọc ở cả gateway, UI và MCP Proxy.

---

## 15. Verification & Review

- **Verification (D10):** gợi ý lệnh khi Add Project (đọc `package.json` scripts, `*.sln/*.csproj`, `go.mod`, `Cargo.toml`, `pyproject.toml`…), người dùng duyệt; Testing step: lấy lease → fingerprint start → chạy tuần tự các lệnh (Job Object, timeout, env sạch) → fingerprint end → lưu kết quả; output stream ra Terminal tab, lưu artifact đã redact.
- **Review (D11):** brief review + schema; agent chạy read-only; validate bằng System.Text.Json + JSON Schema validator nhẹ (tự viết cho schema cố định hoặc thư viện MIT nhỏ); invalid → retry 1 lần → Blocked; tính `effective_verdict` bằng gate; findings lưu + hiển thị.

---

## 16. Security, credentials, secret scanning

- **Local API (D12):** bootstrap token single-use 60s → cookie `HttpOnly; SameSite=Strict` tên riêng theo instance; Host = `127.0.0.1:<port>`; Origin exact match; antiforgery; CSP `default-src 'self'; script-src 'self'; worker-src 'self' blob:; style-src 'self' 'unsafe-inline' (nếu shadcn/Tailwind cần — cố gắng tránh); img-src 'self' data:; connect-src 'self' ws://127.0.0.1:<port>; frame-ancestors 'none'`; `nosniff`, `no-referrer`, `no-store` cho auth. Named Mutex + Named Pipe (ACL chỉ user hiện tại, chỉ lệnh OpenBrowser).
- **MCP Proxy:** ngoại lệ cookie/Origin; bắt buộc bearer + Host.
- **Credentials:** Windows Credential Manager (`CRED_TYPE_GENERIC`, target `KanbanShift/<kind>/<id>`); SQLite chỉ lưu `credential_ref`.
- **Redaction:** bộ pattern (API key Anthropic/OpenAI, Atlassian token, JWT, private key block, `Authorization:` header, connection string) + giá trị secret đã biết được đăng ký runtime → áp dụng cho logs, chat, tool output, artifacts, memory.
- **Repository hygiene:** `.gitignore` theo SPEC mục 17 + `wwwroot/` build output + `tools/poc/**/bin`; **gitleaks** trong pre-commit và CI; CI license check (D19); `SECURITY.md` (private vulnerability reporting).

---

## 17. UI/UX design system

Hướng thiết kế theo **D3** (Warm Paper developer workspace, clean-room theo D19): nền giấy ấm mặc định (light `:root`), nền than ấm cho dark (`.dark`), hỗ trợ chế độ `System` (`prefers-color-scheme`). Accent là **indigo dịu** (`#4B4FC0` light / `#8E92F0` dark), chỉ dùng cho primary action, focus ring và mục đang chọn (selected item). Vẫn là developer workspace — chỉ đổi tông thị giác, không phải bố cục landing page.

### 17.1 Tokens (CSS variables)

| Token | Light — Warm Paper (`:root`, mặc định) | Dark — Warm Charcoal (`.dark`) |
|---|---|---|
| `--background` | `#F7F5EF` | `#1B1A17` |
| `--surface` | `#FBFAF6` | `#22211D` |
| `--card` | `#FFFFFF` | `#292823` |
| `--muted` | `#EFECE3` | `#302E29` |
| `--border` | `#E4E0D5` | `#3A3832` |
| `--input` (viền ô nhập, ≥ 3:1) | `#8F8A7E` | `#7D786C` |
| `--foreground` | `#1C1B18` | `#F2EFE6` |
| `--muted-foreground` | `#5F5C54` | `#B3AEA2` |
| `--subtle-foreground` (icon / text phụ ≥ 14px) | `#8A867B` | `#8E897E` |
| `--primary` (brand accent) | `#4B4FC0` | `#8E92F0` |
| `--primary-foreground` | `#FFFFFF` | `#16152A` |
| `--ring` | `#4B4FC0` | `#8E92F0` |
| `--link` | `#4B4FC0` | `#8E92F0` |
| `--status-success` | `#2A7044` | `#7BC496` |
| `--status-danger` | `#B4382F` | `#F08A80` |
| `--status-warning` | `#8C5810` | `#E3B25C` |
| `--status-running` | `#1F6F86` | `#6CC3D9` |

Kiểm tra contrast tự động (Vitest, WCAG 2.x) cho cả light và dark: ≥ 4.5:1 cho mọi cặp chữ thường (text on surface/card/background/muted và primary-foreground on primary), ≥ 3.0:1 cho viền control (`--input`), focus ring và icon trạng thái.

### 17.2 Typography, density, radii, shadows & layout
- **Typography:**
  - UI body: **IBM Plex Sans** `14px / 1.55`, metadata `13px`, không dùng cỡ chữ `< 12px`.
  - Headings: **Source Serif 4** (OFL, `@fontsource/source-serif-4`, chỉ nạp weight `400` và `500`), **chỉ** dùng cho tiêu đề (headings).
  - Code / IDs / branch / tokens: **JetBrains Mono** `12.5px`.
  - Section labels: bỏ kiểu `UPPERCASE` giãn chữ (`tracking-wide`), dùng sans `13px` weight `600` với `--muted-foreground`.
- **Density & radii (medium density):**
  - Cards & sub-panels: `12px`; inputs: `10px`; buttons & chips: pill (`9999px`); dialogs: `16px`.
- **Shadows:**
  - Card thường: viền `1px` (`--border`) + `0 1px 2px rgb(28 27 24 / 0.04)`.
  - Card đang kéo (dragging): `0 8px 24px rgb(28 27 24 / 0.10)`.
- **Motion:** transitions `150–200ms ease-out`, không animation trang trí, không dùng GSAP, tôn trọng `prefers-reduced-motion`.
- **Layout & Navigation:**
  - Top bar `52px`; left sidebar `200px` (collapsed `56px`, chỉ icon + tooltip), đơn giản hóa còn 3 mục chính: **Board**, **Jira**, **Settings**; right panel mặc định `480px`, resize `360–760px`, collapse; Kanban column `296px`, cuộn ngang board.
  - **Không dùng bottom status bar:** trạng thái kết nối hiển thị dạng indicator dot trên top bar (kèm icon + text khi mất kết nối); telemetry hệ thống (RAM, active agents, queue length, version) đặt trong **Settings → Diagnostics**.

### 17.3 Components & patterns
- Shared primitives (`web/src/components/`): `Button` (`primary`/`secondary`/`ghost`/`icon`, cao `36px`, pill; `icon` bắt buộc `aria-label` + tooltip), `Chip` (icon mang màu trạng thái + text màu ink, pill), `Field` (label luôn hiển thị + lỗi ngay bên dưới), `Tabs` (tối đa 3 tab, gạch chân `2px` `--primary`), `Card`, `Disclosure` (khối mở rộng / Advanced), cùng Command (`Ctrl+K`), Dialog, Resizable panel.
- **Ticket card:** dòng 1 issue key (mono) + type icon + priority icon; dòng 2 title (2 dòng max); dòng 3 status chip (icon màu trạng thái + text ink, D3), provider/model chip, branch (mono, truncate), version badge (Phase 2); footer: progress mini-steps, review status, error indicator, last activity; viền chọn `--primary` khi được chọn.
- **Status luôn có icon + text:** Running (`Loader2` animate), Passed/Approved (`CheckCircle2`), Failed/Rejected (`XCircle`), Blocked/Awaiting (`AlertTriangle`/`Hand`), Queued (`Clock`), Interrupted (`PauseCircle`).
- Icons: **Lucide** only, không emoji.

### 17.4 Accessibility & interaction
- Keyboard: `J/K` di chuyển giữa card, `Enter` mở ticket chat, `[`/`]` thu/mở sidebar, `Ctrl+K` command palette, `Ctrl+Enter` gửi chat, `Alt+M` đổi chat mode trong composer (M6: không dùng `Tab` để Tab vẫn chuyển focus — WCAG 2.1.2), `Esc` đóng dialog.
- **Drag-and-drop có lựa chọn thay thế** (WCAG 2.5.7): menu "Move to…" trên card + dnd-kit keyboard sensor.
- Badge realtime dùng một `role="status"` có ngữ cảnh (vd "PROJ-102 waiting for approval"), không biến mọi badge thành live region.
- Focus ring rõ (`--ring`, indigo), không xóa outline; `prefers-reduced-motion` tắt spinner/transition không cần thiết; transitions `150–200ms ease-out`.
- Chat streaming hiển thị token-by-token (không spinner dài); nút Stop luôn hiện khi Running.

---

## 18. Memory pipeline (Phase 2 — D22)

1. **Phase 1:** `learnings[]` trong output schema mỗi step → `learning_candidates`.
2. **Job `memory.process`** (sau `StepCompleted`, bounded 1): normalize → SHA-256 → exact duplicate (link) → embedding (provider đang chọn) → sqlite-vec top-k candidates (cùng project, cùng `model_id`) → phân loại **xác định** theo ngưỡng: ≥ ngưỡng trùng → `link_related` (không merge tự động); còn lại → memory mới `unverified` → người dùng verify/merge/edit/archive trong UI. Review findings chưa resolved không thành verified knowledge.
3. **Retrieval trước mỗi step:** query từ ticket + step + AC → FTS5 top-n ⊕ vec top-n → **RRF** → filter project/version/status → cắt theo context budget → đưa vào brief (D24) + tool `kanbanshift_search_memory`.
4. **Embedding providers:** Local Model2Vec (mặc định, tải theo yêu cầu, pin revision + SHA-256, lazy load, unload idle), OpenAI-compatible, None; fallback FTS5, không bao giờ fallback sang paid API.

---

## 19. Binary packaging & distribution

- **csproj (D31, đã xác minh — [báo cáo](poc/packaging.md)):** `RuntimeIdentifier=win-x64`, `SelfContained=true`, `PublishSingleFile=true`, `IncludeNativeLibrariesForSelfExtract=true`, **`EnableCompressionInSingleFile=false`**, **`PublishReadyToRun=false`**, `PublishTrimmed=false`, `InvariantGlobalization=false`, `DebugType=embedded`, `IsTransformWebConfigDisabled=true`, `GenerateEmbeddedFilesManifest=true`, `StaticWebAssetsEnabled=false`. Đo PoC: 107 MB exe (~47 MB gzip), warm start ~0,43s, idle ~60 MB WS.
- **Frontend + fonts:** MSBuild target `BeforeTargets=BeforeBuild` khi publish chạy `npm ci && npm run build` trong `web/` (Vite `outDir` → `wwwroot/`) → `EmbeddedResource` + `ManifestEmbeddedFileProvider`. Fonts tự host (IBM Plex Sans, JetBrains Mono) nằm trong bundle Vite. SPA fallback cho client routes; `Cache-Control: immutable` cho asset có hash. Dev mode: Vite dev server proxy `/api`, `/hubs` tới backend.
- **Native dependencies:** pin version + SHA-256 (build fail nếu lệch), license check CI, `THIRD_PARTY_NOTICES.md`; **không commit** exe/`wwwroot`/`vec0.dll`/`node_modules`/publish output. sqlite-vec lazy-load theo connection (D22).
- **`VietFold`** (D29) nằm ở `Infrastructure/Text/`, dùng chung cho branch slug (định dạng slug riêng) và FTS5 (`body` gốc + `body_folded`; normalize cả query lẫn nội dung).
- **Startup sequence (SPEC mục 15):** single-instance check (mutex/pipe) → app data dir → SQLite + migrations → app Job Object → process registry cleanup → detect providers (song song, timeout) → start Kestrel `127.0.0.1` → recover jobs/sessions (Interrupted) → mở browser với bootstrap token.
- **Release (Windows only):** GitHub Actions `windows-latest`: build, test, Playwright, publish → `kanban-shift-<ver>-win-x64.zip` + `SHA256SUMS`; GitHub Release. **Code signing**: chưa có trong Phase 1 → SmartScreen sẽ cảnh báo (ghi trong README/Risks); cân nhắc Azure Trusted Signing sau.
- **Clean-machine smoke test (bắt buộc trước Release 0.1):** Windows Sandbox/VM x64 không .NET, không Node: tải zip từ GitHub Release (có Mark-of-the-Web) → SmartScreen → chạy → browser + bootstrap token → SQLite/FTS5/sqlite-vec → Defender quét exe + DLL giải nén → giả lập lỗi giải nén (TEMP read-only, DLL bị xóa/khóa, hash `vec0.dll` sai) → thông báo lỗi rõ ràng. Checklist lưu `docs/release/smoke-test.md`, kết quả đính kèm mỗi release.
- **npm launcher (Phase 2):** package `kanban-shift` (tên còn trống trên npm tại 2026-12-14 — nên giữ chỗ sớm) + `optionalDependencies` `@kanban-shift/win32-x64` chứa exe; `bin` script chọn binary theo `process.platform/arch` và exec. Tự viết, không sao chép Kandev (D19).

---

## 20. Cross-platform compatibility

Chỉ **win-x64** (D2). Code Windows-specific gom trong `Infrastructure/Windows` và `Infrastructure/Processes`; không tạo interface rỗng cho platform khác. Deferred: Linux, macOS, Windows ARM64, cross-platform CI/credential/process. Khi mở lại: thêm implementation theo ghi chú ở D2/Câu 8 (supervisor pipe-EOF, không dùng `PR_SET_PDEATHSIG` trực tiếp).

---

## 21. Testing strategy (D20)

| Tầng | Công cụ | Phạm vi |
|---|---|---|
| Unit | xUnit | `Decide()` state machine (bảng transition exhaustive), gates D11/D27, retry budgets, AC parser + ID matching, branch slug (tiếng Việt, `đ`, 50 ký tự), permission policy, redaction, schema validation |
| Integration | xUnit + SQLite file tạm + Git thật | migrations, outbox/jobs recovery, fingerprint (rename/delete/untracked/ignored), worktree/branch/publish (remote bare repo tạm), commit/push |
| E2E workflow | `fake-agent.exe` + FakeMcp | full happy path, rework loops, retry limits, manual edit → AwaitingUser, crash → Interrupted, queue/lease, stale completion → Superseded, invalid review JSON → Blocked |
| Contract | transcripts thật đã redact | parser Claude Code/Codex theo từng phiên bản CLI |
| Security | xUnit + HttpClient/WebSocket | toàn bộ danh sách D12 + MCP Proxy token scope |
| Crash recovery | test harness kill process | Job Object dọn process tree; registry cleanup |
| Frontend | Vitest + Testing Library | stores, reducers streaming, composer modes |
| UI E2E | Playwright (Chromium) | board, chuyển ticket giữ conversation, streaming, approval, diff, reconnect replay, keyboard nav, dark/light |
| Live smoke | opt-in env var | 1 ticket nhỏ mỗi provider, giới hạn chi phí |

CI (Windows runner): build → unit/integration → E2E fake → Playwright → gitleaks → license check → publish artifact.

---

## 22. Chat-driven rework, revision invalidation & final gates

```mermaid
sequenceDiagram
    actor U as User
    participant C as Chat/Composer
    participant W as Workflow Engine
    participant S as Sessions
    participant V as Verification
    participant R as Review
    U->>C: "Change code: handle expired token" (mode = Change code)
    C->>W: RequestRework(code)
    W->>W: bump workflow_revision, invalidate test/review
    alt ticket đang Implement & provider hỗ trợ steering
        W->>S: Steer(current session)
    else session khác đang chạy
        W->>S: Interrupt → chờ xác nhận dừng
        W->>S: Start Implement (new revision)
    end
    S-->>W: StepCompleted(rev = current)
    W->>V: Run Testing (fingerprint start/end)
    V-->>W: Passed
    W->>R: Final Code Review (read-only)
    R-->>W: verdict + gate inputs
    W->>W: Final gate (D11 + D27) trong transaction
    W-->>U: Done (Verified)
```

- Ask mode không đổi trạng thái; nếu Ask vẫn làm đổi fingerprint → xử lý như D7.
- Stale completion (revision khác) bị bỏ qua và ghi `Superseded`.

---

## 23. README outline & kế hoạch screenshot/GIF (Phase 2 hoàn thiện)

Cấu trúc (lấy cảm hứng cách trình bày của các developer tool, **không sao chép** Kandev):

1. Logo + **KanbanShift** + tagline "Shift tickets into code." + mô tả 1 câu "Local-first agentic development workspace".
2. Hàng link nhanh: Features · Quick Start · Workflow · Docs · Contributing · Security.
3. **Demo GIF** (≤ 15s): import Jira ticket → Start → Explain/Plan → Implement streaming → Testing pass → Review approve → Done → Commit.
4. *Why KanbanShift* — 4 bullet: Jira-driven, human-in-the-loop gates, local-first, your existing Claude/Codex subscription via official CLIs.
5. **Quick Start** — tải `kanban-shift.exe` từ Releases (khi có); `npx kanban-shift@latest` (chỉ khi đã publish); prerequisites: Windows 10/11 x64, Git, Claude Code và/hoặc Codex CLI đã login, Jira Cloud.
6. Supported agents & authentication (bảng: provider, subscription/API key, capabilities).
7. Workflow diagram (Implement → Testing → Final Code Review) + giải thích gates.
8. Git Worktree vs Local Branch; human intervention (chat modes, manual edits, approvals).
9. Security model (loopback, token, MCP Proxy read-only, không lưu token subscription).
10. Development (build từ source, dev servers, tests), Architecture link, Roadmap (Phase 2).
11. Contributing (clean-room note), Security reporting, License Apache-2.0, Third-party notices.

**Assets:** `docs/screenshots/board-dark.png`, `ticket-chat-streaming.png`, `review-findings.png`, `changes-diff.png`, `before-ticket-start.png`, `board-light.png`; GIF `readme-demo.gif`. Chỉ chụp từ build thật với **Jira demo site** (D28), dữ liệu giả, không lộ credential. **Không** badge/download link/claim cho tới khi có bằng chứng.

---

## 24. MVP scope

- **Core MVP (Phase 1):** như D1 — projects, Jira MCP import + AC, Git (branch, worktree, publish, diff, commit/push), BeforeTicketStart, workflow đầy đủ + chat rework + manual edit, chat streaming/tool calls/approvals, Claude Code + Codex (subscription + API key), MCP Proxy, permission 3 tầng, concurrency/queue, crash recovery, local security, single-file win-x64, `learnings[]` persist.
- **Complete MVP (Phase 2):** Memory + local embedding, Ticket Watcher + Auto Update guardrails, Version History UI + code/doc diff, Hook Engine, Skills, project MCP servers, Gemini CLI + OpenCode, npm launcher, README hoàn chỉnh.

---

## 25. Implementation phases & milestones

### Phase 0 — Verification PoCs (≈ 1–2 tuần)
✅ **Hoàn thành 2026-12-14** — PoC-Claude, PoC-Codex, PoC-AtlassianMCP, PoC-Packaging (+ sqlite-vec load), PoC-Process, PoC-Fingerprint, chính sách subscription ([docs/poc/](poc/)). **Exit:** mỗi PoC có báo cáo `docs/poc/*.md` (kết quả, flag/giao thức đã xác minh, rủi ro còn lại); các quyết định D4/D11/D13/D14/D15 được xác nhận hoặc mở lại.

### Phase 1 — Core MVP
| Milestone | Nội dung |
|---|---|
| **M1 Foundation** | Repo skeleton, license/notices/AGENTS.md, CI Windows, host + embedded SPA, local security D12, SQLite + migrations + writer gate, events/outbox/jobs, Credential Manager, Process Manager + registry, redaction, design tokens + app shell rỗng |
| **M2 Projects & Git** | Project selector, branch dropdown/fetch/switch/publish, fingerprint + watcher, Changes panel + diff 2 mode, BeforeTicketStart (worktree/local branch/remote, slug D29), commit/push (D26) |
| **M3 Jira MCP** | McpHub + OAuth/API token, JiraMcpAdapter (search, import, refresh), AC parser + ID ổn định, Jira page UI, FakeMcp |
| **M4 Providers, Sessions & Chat** | Detection/profiles/auth commands, ClaudeCode + Codex adapters, normalized events + persistence + SignalR replay, permission policy + approvals, MCP Proxy, queue/lease, ticket chat UI, fake-agent + contract tests |
| **M5 Workflow Engine** | State machine + commands, plans (D16), brief builder (D24), Verification module, Review + gates, retry budgets, chat-driven rework, manual edit detection, crash recovery flows, drag-and-drop → commands |
| **M6 UI completion** | Ticket card đầy đủ, Plan/Results tabs, findings UI, diff side-by-side + output ANSI (không Monaco/xterm, giữ CSP chặt), keyboard nav, light mode, accessibility pass |
| **M7 Release 0.1** | Hardening, security & crash tests, performance budget, release pipeline, internal README tạm |

### Phase 2 — Complete MVP
| Milestone | Nội dung |
|---|---|
| **M8 Memory** | PoC-Embedding → providers → pipeline → hybrid search → Memory UI |
| **M9 Watcher & Versions** | Scheduler chung, change detection, Auto Update guardrails (D23), Version History UI + code/doc diff + compare |
| **M10 Hooks & Skills & MCP** | Hook Engine (D25), Skills (global/project, import local/Git, assignment), project MCP servers qua Proxy |
| **M11 More providers** | Gemini CLI, OpenCode (capability-based, không giả lập) |
| **M12 Distribution & README** | npm launcher, README + screenshots/GIF thật, release 1.0 |

---

## 26. Dependencies giữa các phase

```mermaid
flowchart LR
    P0[Phase 0 PoCs] --> M1[M1 Foundation]
    M1 --> M2[M2 Projects & Git]
    M1 --> M3[M3 Jira MCP]
    M1 --> M4[M4 Providers/Sessions/Chat]
    M3 --> M4
    M2 --> M5[M5 Workflow Engine]
    M3 --> M5
    M4 --> M5
    M5 --> M6[M6 UI completion]
    M6 --> M7[M7 Release 0.1]
    M7 --> M8[M8 Memory]
    M7 --> M9[M9 Watcher & Versions]
    M7 --> M10[M10 Hooks/Skills/MCP]
    M7 --> M11[M11 More providers]
    M8 --> M12[M12 Distribution & README]
    M9 --> M12
    M10 --> M12
    M11 --> M12
```

Song song hóa hợp lý: M2 ∥ M3 sau M1; trong M4, provider adapters ∥ chat UI (dựa trên fake-agent); M8 ∥ M9 ∥ M10 ∥ M11.

---

## 27. Acceptance criteria

**M1 Foundation**
- `kanban-shift.exe` (win-x64, single-file) khởi động trên máy sạch không có .NET SDK/Node, mở browser, đăng nhập bằng bootstrap token; lần chạy thứ hai không tạo server mới mà mở tab mới.
- Toàn bộ security tests D12 pass; app chỉ lắng nghe `127.0.0.1`.
- Kill `kanban-shift.exe` bằng Task Manager → không còn process con nào sống (Job Object).
- Migrations idempotent; RAM idle mục tiêu ≤ 150MB (đo, điều chỉnh sau PoC).

**M2 Projects & Git**
- Add/Switch/Remove project; cảnh báo OneDrive; branch dropdown hiển thị ahead/behind sau Refresh.
- BeforeTicketStart tạo đúng branch `PROJ-102-sua-loi-dang-nhap` + worktree `wt\<id>\PROJ-102`; phát hiện collision; không tạo gì khi Cancel.
- Diff hai mode khớp `git diff` thực tế; fingerprint không đổi sau commit, đổi khi sửa/thêm/xóa/rename file không ignored.
- Commit/Push trong app; không có force push; pre-commit hook của repo chạy.

**M3 Jira MCP**
- Kết nối Atlassian Remote MCP (OAuth hoặc API token), search JQL có phân trang, import ticket kèm AC theo nguồn cấu hình; Refresh tạo ticket version mới chỉ khi requirement/AC đổi; ID AC ổn định qua version.

**M4 Providers, Sessions & Chat**
- Phát hiện Claude Code/Codex + trạng thái login qua lệnh chính thức; profile Subscription không truyền API key env.
- Chat stream realtime; chuyển ticket qua lại không mất conversation/không ngắt agent; reload trang → khôi phục đầy đủ qua replay `afterSeq`.
- Lệnh ngoài allowlist tạo Approval Request; lệnh luôn-cấm bị từ chối; agent chỉ thấy MCP Proxy (strict).
- Giới hạn 3 session đồng thời; ticket thứ 4 vào `Queued`.

**M5 Workflow Engine**
- Happy path Backlog → Done với fake-agent và với mỗi CLI thật (live smoke).
- Testing dùng kết quả lệnh thực; thiếu lệnh → Blocked; agent tự chạy test không được tính.
- Review JSON sai schema 2 lần → Blocked; "approved" có finding major → bị hạ.
- Sửa tay ở Done → Testing/AwaitingUser; revert → kết quả cũ hợp lệ lại.
- Chat Change code ở Done → Implement → Testing → Code Review; completion event cũ bị Superseded.
- Kill app giữa Implement → khởi động lại: session Interrupted, không tự resume; Resume hoạt động.
- Kéo thả không bypass Testing/Code Review.

**M6 UI**
- Dark/light đạt contrast; toàn bộ thao tác chính làm được bằng bàn phím; "Move to…" thay thế drag; streaming không làm board re-render (React Profiler).

**M7 Release 0.1**
- Release pipeline tạo zip + SHA256 trên GitHub Releases; gitleaks + license check xanh; tài liệu cài đặt tạm.
- **Clean-machine smoke test pass** (D31): Windows x64 sạch không .NET/Node; SmartScreen, antivirus, native extraction failures đều được kiểm tra và ghi kết quả.

**Phase 2 (tóm tắt)**
- M8: Model2Vec local chạy không Python; tìm kiếm tiếng Việt có dấu/không dấu cho cùng kết quả (`VietFold`); sqlite-vec chỉ load khi cần; retrieval Việt/Anh đạt ngưỡng benchmark PoC; tắt model → FTS5 vẫn hoạt động; zero LLM call bổ sung.
- M9: watcher 5 phút mặc định, countdown tính ở frontend, Auto Update dừng ở AwaitingUser sau Plan Review; không chạy agent khi ticket không đổi.
- M10: hook đổi hash → Untrusted; env hook không chứa secret.
- M11: Gemini/OpenCode khai báo capability thật, Blocked khi thiếu read-only.
- M12: `npx kanban-shift@latest` chạy exe đúng platform; README chỉ chứa claim có bằng chứng.

---

## 28. Technical risks

| # | Rủi ro | Khả năng | Ảnh hưởng | Giảm thiểu |
|---|---|---|---|---|
| R1 | Giao thức/flag Claude Code hoặc Codex thay đổi, hoặc thiếu capability (steering, read-only, structured output, strict MCP); `codex app-server` đang `[experimental]`; Claude Code dùng cờ ẩn `--permission-prompt-tool stdio` | Cao | Cao | PoC Phase 0 (xong), contract tests theo transcript/schema sinh từ CLI, version matrix, capability flags, Blocked thay vì giả lập |
| R14 | Windows sandbox của Codex fail-open im lặng khi chưa cấu hình, hoặc lỗi helper (ACL) khi dùng chung `~/.codex` | Trung bình | Cao | `CODEX_HOME` riêng + `sandbox = "unelevated"`; kiểm `windowsSandbox/readiness` trước mỗi session; lỗi `helper_sandbox_*` → Blocked |
| R2 | Chính sách subscription của provider hạn chế dùng qua ứng dụng bên thứ ba | Trung bình | Cao | D5 (không chạm token), API Key là đường chính thức, theo dõi ToS, README trung thực |
| R3 | Atlassian Remote MCP thiếu tool batch/pagination/`updated` filter, rate limit chặt, OAuth phức tạp với client local | Thấp (PoC xong: batch, phân trang, OAuth DCR đều OK; 100 req/≤60s) | Cao (watcher) | Token bucket chung, watcher nhường quota; watermark lùi 1 phút + hash; D13 cho phép bổ sung REST khi chứng minh MCP thiếu |
| R15 | Bề mặt tool Atlassian do server kiểm soát (tool Beta, `executeWrite`/`executeDestructive` luôn hiện, catalog 454 operation) thay đổi ngoài ý muốn | Trung bình | Cao | Contract test so `tools/list` + input schema với snapshot `tools.json`; allowlist theo tool + operation ở Proxy, tool mới mặc định bị chặn |
| R4 | Race Job Object khi spawn → process cháu thoát khỏi job | Thấp (PoC-Process: StartSuspended → assign → Resume bắt 30/30) | Trung bình | App-level job từ khởi động + session job + `KillOnParentExit` + registry `(pid, creation time)` ([báo cáo](poc/process.md)) |
| R5 | sqlite-vec / `e_sqlite3` native trong single-file (load extension, đường dẫn giải nén, AV quét DLL) | Thấp (PoC: load + giải nén OK) | Trung bình | Hash check; lazy-load; fallback FTS5; phương án B tự giải nén vào `%LOCALAPPDATA%`; clean-machine smoke test trước 0.1 |
| R17 | Nhà cung cấp siết chính sách dùng subscription với công cụ điều phối bên thứ ba / thực thi "ordinary use" không báo trước | Trung bình | Cao (profile Subscription) | Mặc định thận trọng (1 session/provider subscription, Auto Update tắt, dừng khi rate limit), API Key ngang hàng, kiểm tra chính sách mỗi release, `Blocked(ProviderPolicy)` ([báo cáo](poc/subscription-policy.md)) |
| R16 | SmartScreen/antivirus chặn exe chưa ký hoặc DLL giải nén trong TEMP | Trung bình | Trung bình | Smoke test máy sạch mỗi release; hướng dẫn README; code signing trước 1.0 |
| R6 | Tokenizer Model2Vec không tương thích C#; model lớn hơn dự kiến | Trung bình | Trung bình | PoC-Embedding, baseline E5-small, provider OpenAI-compatible, None |
| R7 | Windows MAX_PATH, file lock (AV, OneDrive, IDE) gây lỗi Git/build | Cao | Trung bình | D29, retry có giới hạn cho thao tác FS, thông báo lỗi rõ |
| R8 | Fingerprint chậm trên repo rất lớn (chi phí ≈ `git status`, 20k file ~1,6s trên Windows + Defender) | Trung bình | Trung bình | Chỉ tính tại gate + sau debounce, coalesce 1/workspace, chạy nền; tận dụng fsmonitor nếu repo đã bật; tối ưu `status` + `update-index` khi cần ([báo cáo](poc/fingerprint.md)) |
| R9 | Exe chưa ký → SmartScreen/AV cảnh báo, giảm adoption | Cao | Trung bình | Hướng dẫn README; cân nhắc signing sau 0.1 |
| R10 | Prompt injection từ Jira/Confluence/repo | Cao | Cao | Untrusted delimiters (D24), read-only proxy (D14), permission 3 tầng (D15), Auto Update dừng trước Implement (D23) |
| R11 | Tiêu thụ quota/RAM khi nhiều agent | Trung bình | Trung bình | D17 limits, queue, không agent khi không có task |
| R12 | .NET 11 STS lifecycle / package chưa hỗ trợ .NET 11 | Thấp | Trung bình | `global.json`, PoC-Packaging, kế hoạch nâng lên LTS kế tiếp |
| R13 | AI agent (khi phát triển KanbanShift) sao chép code AGPL của Kandev | Trung bình | Cao (license) | D19: luật trong AGENTS.md/CONTRIBUTING, review, không clone Kandev vào workspace dev |

---

## 29. Tái sử dụng từ reference repositories & license

| Repo | License | Được dùng thế nào |
|---|---|---|
| kdlbs/kandev | **AGPL-3.0** | **Clean-room only**: nghiên cứu hành vi/UX (chat, tool call cards, changes panel, launcher pattern) và ghi nhận bằng lời của mình trong `docs/research/kandev.md`. **Không sao chép** code, CSS, components, assets, prompts, text. Quan sát đã ghi nhận: Go control plane đơn tiến trình phục vụ SPA embedded + REST + WebSocket; agent qua ACP adapter (Node) và Codex app-server thử nghiệm; npm launcher dùng optionalDependencies theo platform; dữ liệu ở `~/.kandev`. |
| zepinto/agentic-kanban | MIT | Ý tưởng board tự di chuyển ticket; có thể tái sử dụng snippet nếu giữ notice (Python → giá trị code thấp) |
| robse7en/AgentFlow | Apache-2.0 | Ý tưởng ticket-driven flow; tái sử dụng cần giữ LICENSE + NOTICE (Rust → giá trị code thấp) |
| nextlevelbuilder/ui-ux-pro-max-skill | MIT | Skill dùng trong thiết kế; output design system được điều chỉnh (mục 17) |

Mọi phần tái sử dụng ghi vào `THIRD_PARTY_NOTICES.md`; CI chặn dependency GPL/AGPL.

---

## 30. Open items (chốt trong lúc implement, không chặn plan)

- Schema chi tiết output của Explain (summary, AC proposals, risks, questions, `learnings[]`).
- Mapping trạng thái Jira khi bật sync status (cấu hình theo project, luôn xác nhận).
- Danh sách lệnh build/test mặc định theo stack cho auto-allow (D15).
- Port mặc định ưu tiên trong `config.json`.
- Ngưỡng similarity cho dedup memory (sau PoC-Embedding).
- Màu brand chính xác khi có SVG logo.
