# KanbanShift — Tasks (DRAFT)

> Checklist công việc. Thứ tự milestone (M1–M12), dependency và acceptance criteria: [`docs/IMPLEMENTATION-PLAN.md`](docs/IMPLEMENTATION-PLAN.md) mục 25–27. Quyết định tham chiếu: `SPEC.md` mục 0 (D1–D30).
>
> Platform: **Windows x64 only** (D2).

## Phase 0 — Verification PoCs (trước khi chốt plan)

Mỗi PoC là một console app nhỏ trong `tools/poc/`, kết quả ghi vào `docs/poc/<name>.md` và mục Technical Risks (plan mục 28).

- [x] **PoC-Claude** (D4, D5, D8, D11) — xong ([báo cáo](docs/poc/claude-code.md)): Claude Code headless `stream-json` in/out — streaming, live steering qua stdin, `--resume`, cancel, read-only mode (Ask/Review), approval request, structured output cho review schema, status/login/logout chính thức, hành vi khi có/không có `ANTHROPIC_API_KEY`.
- [x] **PoC-Codex** (D4, D5, D8, D11) — xong ([báo cáo](docs/poc/codex.md)); còn xác nhận end-to-end trong `CODEX_HOME` riêng sau khi đăng nhập: `codex app-server` JSON-RPC — thread/turn, interrupt, approval, sandbox read-only, `--output-schema` hoặc tương đương, `codex login status`, hành vi với `OPENAI_API_KEY`.
- [x] **PoC-AtlassianMCP** (D13): C# MCP SDK + Streamable HTTP tới `https://mcp.atlassian.com/v2/mcp` — OAuth 2.1 / API token, danh sách tools, search JQL, pagination, `updated` timestamp cho watcher, Confluence search/page fetch, rate limits; Claude Code/Codex kết nối MCP Proxy loopback với bearer token, `--strict-mcp-config` và cơ chế tương đương ở Codex (D14).
  - Báo cáo: [docs/poc/atlassian-mcp.md](docs/poc/atlassian-mcp.md). Còn theo dõi ở M-Jira: refresh token khi hết hạn, luồng API token (Basic), xác nhận write scope bị từ chối khi gọi ghi (không thử trong PoC).
- [x] **PoC-Packaging** (D2): .NET 11 self-contained single-file `win-x64` + React static assets embedded + Microsoft.Data.Sqlite (WAL, FTS5) + SignalR; đo kích thước binary, RAM idle, thời gian khởi động. (sqlite-vec để Phase 2 nhưng kiểm tra sớm khả năng extract/load extension.)
  - Báo cáo: [docs/poc/packaging.md](docs/poc/packaging.md). Chọn: không nén, không R2R (107 MB exe, ~47 MB gzip, khởi động ~0.43s, idle ~60 MB). Còn: chạy thử trên máy sạch, SmartScreen/code signing (trước M12); cột FTS5 `VietFold` cho tiếng Việt không dấu (M8).
- [x] **PoC-Process** (D9): Job Object `KILL_ON_JOB_CLOSE` (app-level job từ khởi động + nested job theo session; kiểm tra race spawn/assign) + async stdio + kill process tree + Process Registry (PID + start time) + crash cleanup.
  - Báo cáo: [docs/poc/process.md](docs/poc/process.md). Chốt: app job + session job; `StartSuspended` → assign → `Resume` (.NET 11); `KillOnParentExit`, `InheritedHandles = []`; registry `(pid, creation time)`; CTRL_BREAK cho test/hook. Còn: hành vi khi không có console (M12).
- [ ] Giữ chỗ tên package `kanban-shift` trên npm (còn trống tại 2026-12-14).
- [x] **PoC-Fingerprint** (D6): tree hash qua index tạm — độ chính xác (rename/delete/untracked/ignored) và hiệu năng trên repo lớn.
  - Báo cáo: [docs/poc/fingerprint.md](docs/poc/fingerprint.md). Chốt: copy index thật làm index tạm (nhanh hơn 4–10 lần `read-tree`), coalesce 1/workspace, không tự bật fsmonitor, cảnh báo untracked lớn. Còn: submodule/symlink/LFS/sparse checkout (M2).
- [x] Xác minh chính sách subscription Anthropic/OpenAI cho ứng dụng bên thứ ba (D5).
  - Báo cáo: [docs/poc/subscription-policy.md](docs/poc/subscription-policy.md). Phù hợp D5; mặc định thận trọng cho profile Subscription; R17.

## Phase 1 — Core MVP

### Foundation
- [x] Repository skeleton theo D21 (1 project, Modules/ + Infrastructure/, web/, tests/, docs/), `.gitignore` (mục 17), secret scanning pre-commit/CI.
- [x] Architecture tests cho ranh giới module; SQL migration runner (`schema_migrations`).
- [x] License (D19): `LICENSE` Apache-2.0, `THIRD_PARTY_NOTICES.md`, `CONTRIBUTING.md` + `CLAUDE.md`/`AGENTS.md` với luật clean-room Kandev, CI license check NuGet/npm.
- [ ] Packaging (D31): csproj single-file (không nén, không R2R, không trim), MSBuild target build Vite, embedded frontend + fonts, pin version + SHA-256 native deps, license check, không commit binaries.
- [x] `VietFold` dùng chung (D29) + định dạng branch slug tách riêng; test tiếng Việt có dấu/không dấu.
- [x] Host: ASP.NET Core trên `127.0.0.1`, embedded frontend, app data dir `%LOCALAPPDATA%\KanbanShift\` (D29), startup sequence (mục 15), kiểm tra `LongPathsEnabled`.
- [x] Local security (D12): bootstrap token → cookie, Host/Origin validation, antiforgery, CSP/headers, Named Mutex + Named Pipe.
- [x] SQLite: migrations, WAL, transactional outbox, persistent job queue, event store, execution logs.
- [x] Windows Credential Manager wrapper.
- [x] Process Manager (D9): app job lúc khởi động, session job, spawn `StartSuspended` → assign → `Resume`, `KillOnParentExit`, `InheritedHandles = []`, stdio `PipeReader`, env scrubbing (D4), Process Registry `(pid, creation time)`, CTRL_BREAK cho verification/hook.

### Projects & Git
- [x] Project selector: Add (chọn folder, nhận diện Git) / Switch / Remove (không xóa source).
- [x] Git Manager: branch list, switch, upstream/ahead/behind, fetch theo yêu cầu, Publish Branch (`push -u`, không force).
- [x] Workspace fingerprint (D6): copy index → `add -A` → `write-tree`, fallback `read-tree HEAD`, coalesce 1/workspace, cảnh báo untracked > 50 MB; filesystem watcher có debounce.
- [ ] Test fingerprint với submodule/symlink/LFS/sparse checkout (PoC F5 — chưa kiểm).
- [x] Changes panel: staged/unstaged/untracked, diff Current Branch và Main (merge-base).
- [ ] BeforeTicketStart hook — **phần Git xong** (API preview/create/reuse/remove, slug D29, `wt\<projectShortId>\<TICKET-ID>`, Local Branch); còn dialog UI (cần ticket ở M3/M5) và remote tùy chọn. `core.longpaths` chỉ bật theo từng lệnh (`-c`), không ghi config: dialog, branch naming (slug D29: `đ`, NFD, 50 ký tự, `check-ref-format`), Worktree tại `wt\<projectShortId>\<TICKET-ID>` + `core.longpaths`, Local Branch, remote tùy chọn, Reuse existing.
- [x] Cảnh báo repo nằm trong OneDrive/Dropbox khi Add Project.

### Jira (MCP-first, D13)
- [x] Shared MCP Client (C# MCP SDK, Streamable HTTP, OAuth/API token) — `JiraGateway`: OAuth DCR+PKCE loopback, API token Basic, token set trong Credential Manager (chia phần), rate limit X-Ratelimit/Retry-After.
- [x] `IIssueTrackerAdapter` + `JiraMcpAdapter`: connect/test, select project, search/filter, ticket details, AC, comments, linked issues, import, refresh. — xong (connect/test/site, project key, JQL search phân trang, evidence view, comments, parent/subtask/issue links, import/refresh + version theo hash).
- [ ] KanbanShift MCP Proxy (D14): endpoint `/mcp/agent` trên loopback, bearer token theo session, allowlist read-only, log/redact/cache/source reference; sinh MCP config tạm + strict mode khi spawn agent. — **xong proxy** (`IAgentMcpProxy.Grant/Revoke`, `kanbanshift_get_ticket_context`); MCP config + strict mode khi spawn agent **xong M4b** (Claude `--strict-mcp-config`, Codex `mcp_servers` trong config); còn tool plan/findings/test output (M5).
- [ ] Write-back lên Jira chỉ qua UI, có xác nhận người dùng.
- [x] AC extraction (D30) — **xong phần parser + ID**: cấu hình nguồn AC theo project (custom field / heading), parser xác định, ID `AC-<n>` ổn định theo hash qua versions; **xong M5a**: AC Jira xác nhận khi Start; thiếu AC → Explain đề xuất → `AwaitingUser(confirmAc)` → người dùng sửa + xác nhận (KanbanShift-defined, không ghi lên Jira); không có AC đã xác nhận thì không vào Plan.

### Providers & Sessions
- [x] Provider adapter: Claude Code, Codex — capability declaration, detect install/login status, Subscription / API Key profile. — **xong M4a** (detect version/login/models/sandbox, CODEX_HOME riêng, profile + API key trong Credential Manager, fake `claude.exe`/`codex.exe` cho test) + **M4b** session adapter (Claude stream-json + control protocol, Codex app-server JSON-RPC).
- [ ] Subscription safeguards (D5): không có nút đăng nhập trong app (chỉ mở terminal chạy lệnh login chính thức), tối đa 1 session/provider subscription mặc định, hiển thị quota, dừng khi rate limit, Codex `clientInfo` attribution, `Blocked(ProviderPolicy)`. — **xong:** không nút đăng nhập, giới hạn 1 session/provider subscription (`SessionOptions.MaxPerSubscriptionProvider`, session khác chờ FIFO, không chặn provider khác), auth hết hạn → dừng + Re-login. **Còn:** hiển thị quota, dừng khi rate limit, `Blocked(ProviderPolicy)`.
- [ ] Permission policy 3 tầng (D15): allowlist/denylist theo project, map sang CLI permission flags, Approval Request UI (once/ticket/project/deny).
- [x] Normalized agent event model + `seq` (D18): adapter mapping, delta flush 1s/4KB, SignalR batching 50ms theo group ticket/project, replay `afterSeq`. — xong M4b (ring buffer 2.000 event, replay ghép event đã lưu từ lần chạy trước, `gap` → client tải lại snapshot).
- [x] Agent session: start, stream, steer, cancel, resume, persist messages/tool calls, partial flag, Interrupted khi restart. — xong M4b (REST `/api/tickets/{id}/sessions`, `/api/sessions/{id}/…`; steer Codex / queue Claude / stop & send; approvals; idle timeout → resume `--resume`/`thread/resume`; tắt app → `Interrupted` có ghi DB trước khi đóng; 14 test end-to-end với fake CLI).

### Workflow
- [ ] State machine: Backlog → Explain → Plan → Plan Review → Implement → Testing → Code Review → Done, transitions qua Workflow Engine (kể cả drag-and-drop). — **xong M5a:** `WorkflowDecider` pure (Start/StepCompleted/ConfirmAc/Retry/Cancel/Change code/Change scope/Drag/RunTests/ManualChanges), mỗi lệnh một transaction (state + transition + `WorkflowChanged`), effect sau commit, completion của revision cũ → `superseded`, crash recovery → `Interrupted(appRestarted)`, retry budget 3/3/3/5 theo revision, structured output sai → retry 1 lần rồi Blocked; tab Workflow + "Move back to" (thay kéo-thả bằng bàn phím). **Xong M5e:** `TicketVersionCreated` → revision mới, Plan/AwaitingUser(ticketChanged), không tự chạy (Auto Update tắt); step đang chạy không bị cắt — thay đổi được giữ (`pending_ticket_version`) và áp dụng khi step kết thúc hoặc Stop; Continue xác nhận AC Jira của version mới rồi Plan lại (hoặc Explain nếu chưa có AC). **Còn:** Auto Update/Notify Only của Ticket Watcher (D23).
- [ ] Explain/Plan artifacts (D16): lưu SQLite có version + hash, plan approved immutable, plan editor UI, MCP Proxy tools `kanbanshift_get_plan`/`kanbanshift_get_ticket_context`, Export plan to repo. — **xong M5a:** plan version + hash, trigger chặn sửa plan đã approve, Plan Review approve plan; xem plan trong tab Workflow. **Xong M5f:** sửa plan trong UI → plan version mới (`created_by = user`, giữ AC mapping) → Plan Review lại (sau Testing thì invalidate kết quả); Export plan to repo thủ công có xác nhận (`docs/plans/<KEY>.md`, tính vào fingerprint); `kanbanshift_get_plan`.
- [ ] Concurrency (D17): global limits, persistent `Queued` queue + Run next, workspace writer lease, one session per ticket, repo lock cho Local Branch.
- [x] Verification module (D10): cấu hình lệnh, đề xuất + duyệt, chạy, Passed/Failed/Blocked. — **xong M5c:** lệnh theo project (`verification_commands`), phát hiện từ package.json/.slnx/.sln/.csproj/go.mod/Cargo.toml/pytest → `proposed`, người dùng duyệt hoặc tự gõ (`approved`); KanbanShift chạy tuần tự trong workspace (`cmd.exe /d /s /c`, job object, process group, timeout → dừng rồi kill), output head+tail đã redact; fingerprint trước/sau (đổi → stale), config hash; không lệnh/timeout/lỗi spawn → Blocked, lệnh required fail → về Implement với output làm feedback; Cancel hủy lệnh đang chạy; panel Verification + kết quả test trong tab Workflow.
- [ ] Review (D11): schema, read-only, Plan gate, Final Code Review gate, findings, retry limits. — **xong M5a:** schema chung + validate chặt, review read-only, fingerprint trước/sau (đổi → invalid), Plan gate (approved, không blocker/major, mọi AC met, đúng plan version), findings làm feedback cho vòng sau. **Xong M5d:** Final gate D27 — cần lần test KanbanShift gần nhất `passed`, cùng revision + ticket version, config hash không đổi, fingerprint test = fingerprint review; thiếu/cũ → `Blocked(testEvidenceStale)` (Run tests / Retry), không quay về Implement.
- [ ] Context injection (D24): step brief builder có token budget, delimiter untrusted data, delta khi resume/steer, lưu brief artifact; MCP Proxy tools `kanbanshift_get_findings`/`kanbanshift_get_test_output`. — **xong M5a:** brief theo step (mục tiêu, luật, AC, plan, feedback), nội dung Jira/feedback bọc `UNTRUSTED`, cắt theo ngân sách ký tự, lưu brief trong `step_runs`. **Xong M5f:** MCP tools `kanbanshift_get_plan`/`kanbanshift_get_findings`/`kanbanshift_get_test_output` (read-only, theo ticket của grant, redact + nhãn untrusted). **Còn:** delta khi resume.
- [ ] `learnings[]` trong structured output mỗi step + persist learning candidates (evidence, provenance, project scope, version) (D22). Chưa xử lý pipeline.
- [ ] Chat-driven rework (D8) và manual edit detection (D7). — **xong phần engine M5a:** Change code / Change scope (revision mới, dừng step đang chạy), `ManualChanges` → Testing/AwaitingUser + invalidate. **Xong M5d:** `ManualChangeWatcher` theo dõi workspace của ticket ở Testing/Code Review/Done, fingerprint khác lần test/review gần nhất → `ManualChanges` (test/review → stale, về Testing/AwaitingUser, không tự chạy test). **Xong M5e:** revert về đúng fingerprint đã test + review pass → khôi phục kết quả, về Done. **Xong M5g:** chat có chọn mode tường minh (Ask / Change code / Change scope, không classifier ngầm); Change code/scope đi qua workflow (revision mới); Ask khi Implement đang chạy → steer/queue vào session của step; Ask bị chặn khi step read-only (Explain/Plan/Review) đang chạy (D17); header hiện mode thật của session. **Còn:** nút "Apply as code change" từ câu trả lời Ask.
- [ ] Revision/fingerprint gating trước Done; bỏ qua completion event cũ.
- [ ] Git delivery (D26) — **đã có:** commit theo file chọn (hook chạy, hiện output khi lỗi), Push/Publish không force + quét secret, Remove worktree có guard. **Còn:** message template theo ticket, Copy PR description, delivery status trên card (cần ticket).

### UI (D3, `ui-ux-pro-max`)
- [x] Design system: tokens dark/light, status colors + icon, typography, density. — **M6b:** đo contrast cả 2 theme (chữ ≥ 4.5:1, viền ô nhập ≥ 3:1): dark `--primary` `#5850EC`, `--status-danger` `#F87171`, thêm `--link`, `--input`; Ctrl+K command palette (điều hướng, theme, panel, mở ticket theo key); Alt+M đổi chat mode (Tab giữ chuyển focus). **M6f:** một vùng `role="status"` có ngữ cảnh báo khi card cần người dùng / bị chặn / xong (vd "PROJ-1 needs you"); focus ring và reduced-motion áp dụng toàn cục.
- [x] Shell: top bar, left sidebar, resizable right sidebar, status bar.
- [x] Kanban board (dnd-kit), ticket card. — **xong M6a:** card đầy đủ (type/priority icon, key mono, title 2 dòng, status icon + text, agent, branch, lý do blocked, mini-steps, test/review chip, last activity, viền trái khi chọn); một API `/projects/{id}/workflows` cho cả board; kéo-thả bằng dnd-kit qua Workflow Engine (server từ chối kéo tiến); menu "Move to…" thay thế kéo-thả (WCAG 2.5.7); J/K di chuyển, Enter mở chat; Backlog → mở form Start.
- [ ] Ticket chat (Kandev-inspired): streaming, markdown sanitize, tool calls, terminal output, diff, mode selector, approvals, findings, session selector, scroll persistence. — **xong M4b:** tab Chat (Ask read-only): streaming theo seq + replay khi mất event/reconnect, tool call thu gọn, approval card (Allow once/Deny), Steer/Queue/Stop & send/Interrupt/End session, chọn agent sẵn sàng. **Xong M6c:** Markdown an toàn (react-markdown + GFM; bỏ raw HTML, chỉ link http/https/mailto, không tải ảnh — ảnh thành link để tránh rò dữ liệu qua URL ảnh) cho câu trả lời agent, mô tả/comment Jira, plan, tóm tắt review. **Xong M6d:** output lệnh/tool hiển thị màu ANSI (map sang token theme, bỏ escape khác, xử lý `\r`); diff Unified/Split có số dòng (không dùng Monaco/xterm để giữ CSP chặt); sửa lỗi nhận nhầm path bắt đầu bằng "R" là rename trong `GitDiffService`. **Xong M6e:** findings UI (severity icon + text, file:line mở diff của file trong workspace của ticket, đánh dấu resolved chỉ để theo dõi — không đổi gate), chọn session cũ (chỉ xem), nhớ vị trí cuộn theo session. **Review dialogue (D11):** finding id ổn định `F-n`; Plan/Implement trả lời từng finding blocker/major (`fixed`/`wont_fix`), review sau re-check theo id (`resolved`/`still_open`/`accepted`); câu hỏi của reviewer và bất đồng giữa hai agent chờ người dùng trả lời (không tốn retry budget), câu trả lời vào brief như chỉ dẫn tin cậy; UI form trả lời + lịch sử re-check. **Còn:** Allow cho ticket/project (D15).
- [ ] Provider settings, Jira/MCP settings, project settings. — **Provider settings xong** (Settings → Providers).

### Test infrastructure (D20)
- [ ] `fake-agent.exe` (stream-json + app-server JSON-RPC, kịch bản YAML) và fake MCP server.
- [ ] E2E workflow tests với fake agent + repo Git tạm.
- [ ] Contract tests từ transcript CLI thật đã redact; CLI version compatibility matrix.
- [ ] Playwright E2E với backend fake agent; Vitest cho frontend logic.
- [ ] Live smoke tests opt-in.

### Release
- [x] Windows build + test pipeline (GitHub Actions), single-file `kanban-shift.exe`, GitHub Release. — **M7b:** `tools/release/package.ps1` (exe + zip + `SHA256SUMS.txt`, kiểm publish chỉ 1 file và `--version`), gitleaks + license npm/NuGet (`tools/release/check-nuget-licenses.ps1`, gói SQLite ghim SHA-256 file license) chạy trước khi phát hành; `docs/release/INSTALL.md` nằm trong zip. **M7c:** performance budget `tools/release/measure.ps1` (exe ≤ 130 MB, cold ≤ 5 s, warm ≤ 2 s, idle ≤ 150 MB WS / 100 MB private, stop ≤ 5 s) là gate trong release; baseline 0.1.0-rc.1: 112 MB, ~0,6 s, 73 MB ([performance.md](docs/release/performance.md)).
- [ ] **Clean-machine smoke test trước Release 0.1 (D31, bắt buộc):** Windows x64 sạch không .NET/Node — SmartScreen/Mark-of-the-Web, antivirus (Defender), lỗi giải nén native (TEMP, DLL thiếu/khóa, hash sai), SQLite/FTS5/sqlite-vec; checklist `docs/release/smoke-test.md`. — **M7d:** checklist + `tools/release/smoke-test.ps1` (tự động: không .NET/Node, SHA-256, MOTW, chữ ký, doctor SQLite/FTS5, start/dashboard/401/stop, thư mục giải nén không ghi được, DLL bị xóa/khóa/hỏng, data folder không ghi được, Defender). Đã chạy thử trên máy dev (không phải máy sạch) và sửa 2 lỗi. **Còn:** chạy trên máy Windows x64 sạch với asset tải từ GitHub Release (cần VM; Windows 11 Home không có Windows Sandbox); sqlite-vec chờ M8.
- [x] Security integration tests (D12), crash recovery tests (D9). — **M7a:** thêm: không token/cookie/CSRF nào lọt vào log, test run dở khi restart → `aborted` (không bao giờ pass), exe khởi động lỗi → thông báo rõ + exit 1. Hardening: file log redact `logs/kanban-shift-*.log` (giữ 14), `startup-error-*.log`, `doctor` kiểm SQLite/FTS5; sửa exit code luôn 0 (app Job Object bị dispose khi process còn trong job) và lỗi release mutex khác thread.
- [x] Checklist release: kiểm tra lại chính sách subscription Anthropic/OpenAI ([subscription-policy.md](docs/poc/subscription-policy.md)). — `docs/release/checklist.md` (rc tag → smoke test máy sạch → tag chính thức).

## Phase 2 — Complete MVP

- [ ] **PoC-Embedding** (D22): Model2Vec `potion-multilingual-128m` trong C# (native lookup + pooling hoặc ONNX Runtime), tokenizer compatibility, INT8, chất lượng retrieval Việt/Anh/cross-language/thuật ngữ, dedup, cold-start, throughput, RAM peak/idle, disk size, license; baseline Multilingual-E5-small INT8.
- [ ] Embedding providers: Local (mặc định, tải theo yêu cầu, pin revision + SHA-256, lazy load/unload), OpenAI-compatible, None; fallback FTS5, không fallback sang paid API.
- [ ] Memory pipeline: normalize → hash → exact dup → semantic candidates → link/version; provenance; zero LLM call bổ sung.
- [ ] FTS5 hai cột (`body` gốc + `body_folded` qua `VietFold`), normalize cả query và nội dung; test Việt có dấu/không dấu.
- [ ] sqlite-vec lazy-load theo connection cần vector, kiểm SHA-256, `EnableExtensions(false)` sau khi load.
- [ ] Hybrid search: FTS5 + sqlite-vec + RRF, metadata/project/version filtering, context budget.
- [ ] Memory UI: verify, merge, edit, archive.
- [ ] Ticket Watcher: scheduler chung, interval cấu hình (mặc định 5 phút), modes Disabled/Notify Only/Auto Update, change detection.
- [ ] Ticket Version History: snapshots, versions, code diff/doc diff, compare versions UI.
- [ ] Automatic code/doc update khi requirements đổi, theo guardrails D23: phân loại theo field, comment allowlist/`[REQ]`, auto chỉ đến Plan Review → AwaitingUser → Approve & Implement, debounce 15 phút, giới hạn auto-run/ngày, xếp hàng khi đang bận.
- [ ] Hook Engine (D25): Global + Repository Hooks, provider-agnostic, order Global → Repository, override/disable, dedup per event, repo hook suggestions + Trust theo content hash (definition + script), blocking/non-blocking, env làm sạch, execution history; đủ 14 hook events.
- [ ] Project-specific Skills, MCP Servers (qua MCP Proxy D14).
- [ ] Gemini CLI, OpenCode adapters.
- [x] npm launcher (`npx kanban-shift@latest`) — `packaging/npm`; publish khi có tag + `NPM_TOKEN`.
- [x] WinGet manifest (`Dattrong0512.KanbanShift`, portable) + release workflow; CLI `doctor`/`status`/`stop`/`update`/`.`; onboarding screen.
- [ ] README theo phong cách Kandev + screenshots/GIF thật.

## Deferred (D2)

- Linux, macOS, Windows ARM64, cross-platform process management/credential storage/CI.
