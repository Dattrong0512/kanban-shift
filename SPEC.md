# KanbanShift — Local-first Agentic Kanban

> **Shift tickets into code.** — Local-first agentic development workspace

## 0. Locked Decisions (Design Review)

Các quyết định dưới đây được chốt trong buổi design review (grilling). **Khi mâu thuẫn với nội dung các mục phía sau, mục 0 được ưu tiên.**

Implementation plan chi tiết: [`docs/IMPLEMENTATION-PLAN.md`](docs/IMPLEMENTATION-PLAN.md). Checklist: [`TASKS.md`](TASKS.md).

### D1. Phạm vi theo phase

Phase chỉ xác định thứ tự triển khai, không loại bỏ tính năng. Không xây abstraction chỉ để chuẩn bị cho tính năng chưa triển khai.

- **Core MVP — Phase 1:** Add/Remove/Switch Project; Jira MCP và import ticket; Git branch selector, worktree, remote tracking; track changes và diff (Current Branch / Main); BeforeTicketStart hook; workflow đầy đủ gồm chat-driven rework; ticket chat, streaming, tool calls, human intervention; Claude Code và Codex (Subscription + API Key); SQLite persistence; single-file binary Windows x64.
- **Complete MVP — Phase 2:** Semantic Memory (sqlite-vec, FTS5, embedding, dedup); Ticket Watcher (mặc định 5 phút); automatic code/doc update khi requirements đổi; Ticket Version History, code diff và doc diff; project-specific Skills, Hooks, MCP Servers; Gemini CLI và OpenCode; npm launcher; README theo phong cách Kandev.

### D2. Platform — Windows x64 only

- Toàn bộ sản phẩm hiện chỉ hỗ trợ `win-x64`, output `kanban-shift.exe` (self-contained single-file). Chỉ cần Windows build, test và release pipeline.
- Dùng Windows Job Object, Windows Credential Manager, Named Mutex/Named Pipe và Windows native APIs khi cần.
- Tạm hoãn: Linux, macOS, Windows ARM64, Unix supervisor, POSIX process groups, cross-platform credential storage, cross-platform CI/CD. Không nghiên cứu hoặc triển khai ở thời điểm hiện tại.
- Chỉ tạo interface ở ranh giới thực sự (provider adapter, issue tracker adapter). Process manager là class cụ thể cho Windows.
- Đóng gói chi tiết theo **D31** (đã xác minh ở PoC-Packaging).

### D3. UI/UX & Brand

- **D3-a (Theme):** Warm paper light theme mặc định (`:root`), hỗ trợ warm charcoal dark theme (`.dark`) và tùy chọn `System` (lắng nghe `prefers-color-scheme`).
- **D3-b (Accent):** Indigo dịu hơn (`#4B4FC0` trên light / `#8E92F0` trên dark), **chỉ** dùng cho primary action, focus ring và mục đang chọn (selected item). Không dùng màu accent cam đất/terracotta.
- **D3-c (Workspace):** Vẫn là developer workspace — chỉ đổi tông thị giác (giấy ấm, chữ mực, khoảng thở vừa phải), **không** chuyển sang bố cục SaaS landing page. Tuân thủ clean-room (D19): không sao chép font, logo, CSS, hình ảnh hay màu thương hiệu từ bên thứ ba.
- **Màu trạng thái:** green = passed/approved; red = failed/error/rejected; amber = blocked/waiting for approval; teal/cyan = running. **Luôn kèm icon và text** (chip dùng icon mang màu trạng thái, chữ màu ink), không chỉ dựa vào màu.
- **Typography & điều hướng:** IBM Plex Sans `14px` cho UI, bổ sung **Source Serif 4** (OFL, chỉ nạp weight 400 và 500) **chỉ** cho tiêu đề (headings), JetBrains Mono `12.5px` cho code/ID/branch; mật độ trung bình (medium density). Thanh điều hướng bên trái tinh gọn còn 3 mục chính (**Board**, **Jira**, **Settings**); bỏ bottom status bar (chuyển trạng thái kết nối thành indicator dot ở top bar kèm chữ khi mất kết nối, chuyển RAM/Agents/Queue sang Settings → Diagnostics).
- Full logo trên top bar, compact icon khi sidebar thu gọn/favicon. Logo PNG hiện có là branding reference; thiếu SVG gốc không phải blocker.

### D4. Tích hợp AI provider

- C# spawn **CLI chính thức** qua stdio với giao thức có cấu trúc: Claude Code headless `stream-json` (input + output, control protocol qua stdin/stdout, `--session-id`/`--resume`); Codex `codex app-server` (JSON-RPC qua stdio, thread/turn, interrupt, approval).
- **Không có Go** trong kế hoạch cho tới khi có bằng chứng C# không làm được (PTY trên Windows dùng ConPTY qua P/Invoke).
- Không dùng SDK TypeScript/Python (vì kéo theo Node/Python runtime).
- **Environment của process con = allowlist** (`SYSTEMROOT, SystemDrive, WINDIR, COMSPEC, PATHEXT, PATH, USERPROFILE, HOMEDRIVE, HOMEPATH, APPDATA, LOCALAPPDATA, PROGRAMDATA, ProgramFiles*, TEMP, TMP, USERNAME, USERDOMAIN, COMPUTERNAME, NUMBER_OF_PROCESSORS, PROCESSOR_ARCHITECTURE, OS`) + inject tường minh. **Không** dùng cách xóa từng biến (blacklist). Áp dụng cho agent, verification commands và hooks. *(PoC-Claude F3/F4: `ANTHROPIC_API_KEY` và `ANTHROPIC_AUTH_TOKEN` trong env đều thắng OAuth; `ANTHROPIC_AUTH_TOKEN` không lộ qua `init.apiKeySource`; env cha thực tế có 39 biến `ANTHROPIC_*`/`CLAUDE*`.)*
- Profile Subscription không inject key nào; profile API Key inject đúng một key lấy từ Windows Credential Manager.
- **Lớp kiểm tra thứ hai:** sau `system/init`, đối chiếu `apiKeySource` với profile (Subscription → phải là `none`); sai → hủy session, báo "billing source mismatch".
- **Capability & model discovery** qua control request `initialize` (~1s, không gọi model): models, effort levels, permission mode, version, capabilities. Không hardcode danh sách model.
- **Live steering của Claude Code = `Queued`:** tin nhắn gửi giữa turn được xử lý sau khi turn hiện tại kết thúc. Composer có **Send (queue)** và **Stop & send** (`interrupt` ~50ms rồi gửi). Không giả lập chèn giữa turn.
- **Cờ mặc định Claude Code:** `-p --input-format stream-json --output-format stream-json --verbose --include-partial-messages --session-id <uuid> --setting-sources "" --settings <json KanbanShift sinh> --strict-mcp-config --mcp-config <proxy> --append-system-prompt <brief>`. `--setting-sources ""` để `.claude/settings.json` của repo (có thể chứa hooks/permissions) không tự kích hoạt; `CLAUDE.md` của repo vẫn được nạp (D24).
- **Quota subscription** lấy từ event `rate_limit_event` (cửa sổ 5 giờ/7 ngày: utilization, resetsAt, status, overage); usage/cost lấy từ `result` (`usage`, `total_cost_usd`, `num_turns`).
- Parser luôn xét `result.is_error` (lỗi có thể đi kèm `subtype: "success"`).
- **Codex (PoC-Codex):** spawn `codex.exe app-server` **native** (binary nằm trong gói npm `@openai/codex-win32-x64`; không cần Node khi chạy). JSON-RPC NDJSON: `initialize` → `initialized` → `thread/start` → `turn/start`; điều khiển `turn/steer`, `turn/interrupt` (~120ms), `thread/resume`. **`LiveSteering = Inject`** (steer chèn vào turn đang chạy). **Luôn truyền `model` tường minh** lấy từ `model/list` (model mặc định trong config người dùng có thể không hợp lệ → `modelNotFound`). Lỗi turn đọc từ `turn.error.codexErrorInfo`. Usage từ `thread/tokenUsage/updated`; quota từ `account/rateLimits/read|updated`. `app-server` đang `[experimental]` → contract tests dựa trên schema sinh bởi `codex app-server generate-json-schema` của từng phiên bản.
- Flag/giao thức CLI được giữ bằng contract tests theo transcript từng phiên bản (D20). Chi tiết: [`docs/poc/claude-code.md`](docs/poc/claude-code.md), [`docs/poc/codex.md`](docs/poc/codex.md).

### D5. Authentication của subscription

- KanbanShift **không đọc, copy, lưu hay refresh token subscription**. Login/re-auth = mở terminal chạy lệnh login chính thức của CLI (Claude Code: `claude auth login`); status = lệnh status chính thức (`claude auth status`); logout = lệnh logout chính thức (`claude auth logout`), có confirm.
- **Trạng thái auth 3 mức:** *Unknown* → *Reported* (lệnh status báo đã login) → *Verified* (lượt gọi gần nhất thành công). `auth status` **không** chứng minh gọi được (PoC-Claude F2: OAuth hết hạn vẫn báo `loggedIn: true`). Lỗi xác thực trong stream → `AuthExpired` + nút **Re-login**.
- **Codex dùng `CODEX_HOME` riêng của KanbanShift** (`%LOCALAPPDATA%\KanbanShift\providers\codex\`) với `config.toml` do KanbanShift sinh (`notify = []`, `[windows] sandbox = "unelevated"`, chỉ MCP proxy). Lý do (PoC-Codex F3–F5): home mặc định `~/.codex` làm rò MCP servers, `AGENTS.md`, skills, hooks, `notify` của người dùng vào session (override `config` chỉ gộp, không thay thế; ~28k input tokens cho prompt 1 dòng) và có thể làm hỏng Windows sandbox. **Đăng nhập:** người dùng chạy lệnh chính thức `codex login` với `CODEX_HOME` trỏ tới home này (một lần) — không copy `auth.json` (đúng nguyên tắc trên). Status: `account/read`.
- **Provider detection chỉ dùng CLI người dùng tự cài** (PATH → `%USERPROFILE%\.local\bin\claude.exe` → đường dẫn cấu hình tay). Không dùng binary nội bộ mà ứng dụng khác đóng gói (vd Claude desktop app).
- API Key là đường chạy chính thức thứ hai (không phải fallback), lưu trong Windows Credential Manager; SQLite chỉ lưu reference.
- README ghi "uses your locally installed and authenticated agent CLI".
- **Chính sách subscription đã xác minh** ngày 2026-12-14 ([docs/poc/subscription-policy.md](docs/poc/subscription-policy.md)). Mô hình này phù hợp: Anthropic cho phép người dùng đăng nhập Claude Code **nguyên bản** bằng subscription của chính họ, nhưng cấm app bên thứ ba cung cấp claude.ai login hoặc thu thập/làm trung gian credential. OpenAI mô tả `codex app-server` là giao diện tích hợp Codex vào sản phẩm. Bổ sung:
  - **Không có nút "Sign in with Claude/ChatGPT"** trong UI. Nút Login chỉ mở terminal chạy lệnh login chính thức của CLI.
  - **Mặc định thận trọng cho profile Subscription** (hạn mức gói giả định "ordinary, individual usage"):
    - Tối đa 1 agent session đồng thời cho mỗi provider subscription (cấu hình được, có cảnh báo khi tăng).
    - Auto Update (D23) tắt mặc định.
    - Hiển thị quota.
    - Gặp rate limit thì dừng và hỏi người dùng, không retry dồn dập.
  - **API Key** được khuyến nghị cho tự động hóa nặng; UI giải thích lý do.
  - Codex `initialize.clientInfo = { name: "kanban_shift", title: "KanbanShift", version }` để attribution.
  - **Không bundle/preinstall** Claude Code/Codex. Không dùng tên/logo Claude Code, Anthropic, OpenAI trong tên sản phẩm, logo hay icon.
  - Nếu nhà cung cấp chặn: `Blocked(ProviderPolicy)` + hướng dẫn. Không tự chuyển sang API billing.
  - Kiểm tra lại các trang chính sách là một mục trong checklist mỗi release.

### D6. Workspace content fingerprint

- Fingerprint = Git tree hash của working tree qua **index tạm**: **copy `<gitdir>/index` → `<tmp>`** → `GIT_INDEX_FILE=<tmp> git add -A -- .` → `git write-tree` → xóa `<tmp>`. Không ghi vào index thật. Fallback khi chưa có index: `read-tree HEAD`, hoặc index rỗng nếu chưa có commit.
- **Đã xác minh ở PoC-Fingerprint** ([docs/poc/fingerprint.md](docs/poc/fingerprint.md)):
  - Đúng với sửa/xóa/thêm/rename/nhị phân/CRLF; bỏ qua file ignored, thư mục rỗng và việc chỉ đổi mtime. Theo working tree, không theo staging. Chạy đúng trong worktree. 8 phép tính song song cùng thao tác git của người dùng không lỗi lock.
  - **Copy index nhanh hơn `read-tree HEAD` 4–10 lần** (20k file: 1,6s so với 7,2s) với cùng kết quả. Chi phí ≈ `git status`.
  - Tối đa 1 phép tính mỗi workspace (coalesce), chạy nền, có timeout.
  - fsmonitor chỉ giúp ~30% và **không được tự bật** (dùng nếu repo đã bật sẵn).
  - Giới hạn được chấp nhận: rename chỉ đổi hoa/thường không được phát hiện trên Windows (`core.ignorecase`), giống `git status`.
  - `git add` ghi blob unreachable vào `.git/objects`; cảnh báo khi có file untracked không ignore lớn hơn 50 MB, không tự sửa `.gitignore`.
- Chụp tại: bắt đầu/kết thúc Testing, bắt đầu/kết thúc Review, trước khi chuyển Done. Kết quả có fingerprint đầu ≠ cuối → `stale`.
- Filesystem watcher chỉ kích hoạt tính lại fingerprint (debounce), không tự invalidate.
- Phạm vi: mọi file không bị ignore, kể cả docs. Revert về nội dung cũ → fingerprint cũ → kết quả cũ hợp lệ trở lại.

### D7. Chỉnh sửa thủ công của người dùng

- Ticket ở Testing/Code Review/Done, không có agent đang ghi, fingerprint đổi → invalidate test/review, phát `VerificationInvalidated`, chuyển ticket về **Testing / `AwaitingUser`** (reopen nếu đang Done).
- Banner "Manual changes detected": **Run Tests** / **Ask AI to change** (→ Implement) / revert (fingerprint cũ → khôi phục kết quả cũ).
- **Không tự chạy test.** Kéo ticket sang Testing cũng là xác nhận "đã sửa xong".
- Khi agent đang chạy trong workspace: mọi thay đổi thuộc step hiện tại; UI cảnh báo xung đột. Backlog/Explain/Plan: chỉ cập nhật diff.

### D8. Chat intent — mode tường minh

- Composer có mode selector: **Ask** (không đổi trạng thái, agent chạy **read-only**), **Change code** (→ Implement, hoặc steer session Implement hiện tại), **Change scope** (→ Plan → Plan Review).
- Mặc định: Implement → Change code; các cột khác → Ask.
- **Read-only (Ask) = giới hạn tool**, không dùng plan mode. Claude Code: `--tools Read,Grep,Glob --permission-mode dontAsk --permission-prompts none`. *(PoC-Claude F10: plan mode vẫn gọi `Write` để ghi plan vào `%USERPROFILE%\.claude\plans\…`, tốn gấp ~8 lần.)* Fingerprint trước/sau vẫn là lưới an toàn (D7). Codex: `sandbox: read-only` + `approvalPolicy: never`, **chỉ hợp lệ khi `windowsSandbox/readiness == ready`** (xem D15).
- Khi agent đang chạy: **Send (queue)** mặc định, **Stop & send** = interrupt rồi gửi (D4).
- Không dùng LLM classifier ngầm. Agent ở mode Ask có thể đề xuất; UI hiện "Apply as code change" (có confirm).

### D9. Process management & crash recovery

- Mọi process agent/test/hook gắn vào Windows Job Object `KILL_ON_JOB_CLOSE` — không có agent mồ côi.
- Persistent Process Registry: lưu PID + process start time; khi khởi động kill process sót lại chỉ khi start time khớp.
- **Đã xác minh ở PoC-Process** ([docs/poc/process.md](docs/poc/process.md)):
  - **App job:** `kanban-shift.exe` tự gán vào app job ngay bước đầu khởi động. Kill app bằng Task Manager → cả cây chết trong ~14 ms; không có job thì 7/7 process mồ côi. Job lồng nhau hoạt động kể cả khi launcher đã đặt app vào job khác.
  - **Spawn không race** bằng API .NET 11: `StartSuspended = true` → `AssignProcessToJobObject(sessionJob)` → `SafeProcessHandle.Resume()`. Gán sau khi start mất cháu 30/30 lần khi luồng chậm 150 ms.
  - Bật thêm cho mọi spawn: `KillOnParentExit = true`, `InheritedHandles = []`.
  - Mỗi agent session / verification run / hook có **session job** riêng; Cancel = `TerminateJobObject`, kill cả cây trong <1 ms, không ảnh hưởng job khác. `StartDetached` không thoát được job.
  - **Dừng mềm:** agent dùng interrupt theo giao thức. Test runner/hook spawn với `CreateNewProcessGroup = true` và nhận `GenerateConsoleCtrlEvent(CTRL_BREAK)`, sau grace period thì `TerminateJobObject`. `Process.Signal(SIGINT/SIGTERM)` không được hỗ trợ trên Windows.
  - **Registry key** = `(pid, creation time FILETIME 100 ns)`: khớp → kill cây; lệch → PID đã tái sử dụng, **không kill**; không còn → xóa entry.
- Khi khởi động lại: job nội bộ chạy tiếp (idempotent, retry, backoff); agent session `Running` → `Interrupted`, chụp fingerprint; **không tự resume** — người dùng chọn Resume (CLI session id) hoặc Restart step. Test run dở → `Aborted`, không bao giờ là pass.
- Tin nhắn stream dở được lưu với cờ `partial`, không đưa vào memory pipeline. Ticket Watcher chỉ check bù một lần mỗi ticket.

### D10. Verification (Testing)

- Verification commands thuộc cấu hình project (`name`, `command`, `cwd`, `timeout`, `required`). App tự đề xuất từ `package.json`, `*.sln`/`*.csproj`, `go.mod`, `Cargo.toml`, `pyproject.toml`…; **người dùng phải duyệt** từng lệnh, kể cả lệnh do agent đề xuất.
- Chỉ Verification module của KanbanShift chạy Testing (qua Process Manager, đúng workspace, chụp fingerprint, lưu exit code/thời gian/output đã redact). Test do agent tự chạy khi Implement **không** được ghi vào `test_results`.
- Passed (mọi required exit 0, fingerprint không đổi) → Code Review. Failed → Implement (inject output lỗi đã cắt gọn). Không có lệnh/timeout/không chạy được → **Blocked**.

### D11. Review — structured output & approval gates

- Plan Review và Final Code Review đều **read-only** theo cùng cơ chế giới hạn tool ở D8 (không dùng plan mode); chụp fingerprint trước/sau, đổi → `Invalid`; provider không hỗ trợ read-only an toàn → Blocked. Reviewer chỉ đề xuất, Code Provider sửa.
- **Native structured output đã xác minh với Claude Code:** `--json-schema <schema>` → `result.structured_output` đúng schema (PoC-Claude #7). Áp dụng cùng cơ chế cho output của Explain (D30), Plan (D16) và `learnings[]` (D22). Codex: `outputSchema` trong `turn/start` → tin nhắn cuối là JSON đúng schema (đã xác minh).
- Shared JSON schema: `verdict` (`approved` | `changes_requested`), `summary`, `findings[]` (`id`, `severity` blocker|major|minor|nit, `file`?, `line`?, `title`, `detail`), `acceptanceCriteria[]` (`criterionId`, `status` met|not_met|unclear, `evidence`). Ưu tiên native structured output; fallback fenced JSON + strict validation; invalid → retry 1 lần → Blocked. Không suy verdict từ free-text, không dùng LLM classifier.
- **Plan gate:** verdict approved; không blocker/major; mọi AC được plan giải quyết đầy đủ (không not_met/unclear/bỏ sót); plan hash, ticket version, workflow revision hợp lệ; fingerprint không đổi trong review. Reject → Plan, inject findings.
- **Final Code Review gate:** verdict approved; không blocker/major; mọi AC met; required verification đã pass; fingerprint hiện tại = fingerprint verification thành công; ticket version, workflow revision, verification config hash hợp lệ; fingerprint không đổi trong review; không có pending rework/conflicting execution.
- **Review dialogue (bổ sung):** agent không nói chuyện trực tiếp với nhau; KanbanShift chuyển findings có cấu trúc giữa các step.
  - KanbanShift gán id ổn định `F-n` cho mỗi finding (id của reviewer bị bỏ qua).
  - Plan/Implement trả `findingResponses` (`fixed` | `wont_fix` + lý do) cho **mọi** finding blocker/major còn mở; thiếu → output không hợp lệ (retry 1 lần, nêu id thiếu).
  - Review kế tiếp nhận các finding đó kèm phản hồi, trả `previousFindings` (`resolved` | `still_open` | `accepted`) cho từng id. Gate: blocker/major chưa re-check hoặc `still_open` → không đạt.
  - Reviewer dùng severity `question` khi chỉ người dùng mới quyết được (yêu cầu mơ hồ). Câu hỏi, hoặc bất đồng (producer `wont_fix` + reviewer `still_open` trên blocker/major) → `AwaitingUser(reviewQuestion)`, **không** tốn retry budget.
  - Câu trả lời của người dùng vào brief của producer và reviewer như chỉ dẫn tin cậy (nằm ngoài khối UNTRUSTED); câu hỏi do agent viết vẫn là untrusted.
- Phân biệt `ChangesRequested` / `Invalid`/`Stale` / `Blocked`; Invalid/Blocked không phải code defect.
- Findings UI: severity, file/line, title, detail, evidence, resolution status; click mở file/diff; checkbox chỉ để theo dõi, không bypass gate. Lưu theo review run và ticket version.
- Giới hạn mặc định (cấu hình theo project): Plan Review 3, Final Code Review 3, Testing 3, budget chung implementation rework 5 vòng mỗi workflow revision. Không reset khi restart/resume/chuyển về Implement; Testing và Code Review không reset counter của nhau. Vượt giới hạn → Blocked.
- Ngữ nghĩa workflow revision và budget theo revision: xem **D27**.
- System.Text.Json + lightweight schema validation; lưu raw response và kết quả đã validate.

### D12. Local API security & single instance

- Bind `127.0.0.1` duy nhất; preferred port trong `config.json`, bận thì để OS cấp. Không 0.0.0.0, không remote flag, không CORS. Frontend/REST/SignalR cùng origin.
- Bootstrap token 256-bit, single-use, hết hạn 60s, qua `http://127.0.0.1:<port>/auth#t=<token>` → `history.replaceState` → POST → consume nguyên tử → opaque session → cookie `HttpOnly; SameSite=Strict; Path=/`, không Domain, tên cookie riêng theo instance, session chỉ trong memory, mất khi restart. Không localStorage/sessionStorage, không JWT/OAuth/user accounts.
- Canonical host chỉ `127.0.0.1:<actual-port>` (launcher, redirect, link nội bộ đều dùng 127.0.0.1); không tin forwarded headers. Origin exact match cho auth exchange, mutation REST, SignalR negotiate/WebSocket. Không GET cho mutation. Antiforgery làm defense-in-depth.
- Named Mutex (một instance mỗi Windows user) + Named Pipe (chỉ user hiện tại; chỉ lệnh OpenBrowser; không trả token).
- CSP chặt, không script từ CDN, `frame-ancestors 'none'`, `nosniff`, `no-referrer`, `no-store` cho auth. Sanitize Markdown từ AI, Jira, tool output; không render HTML/JS tùy ý.
- Không log bootstrap token, cookie, Authorization header, API key, Jira credential.
- Không tuyên bố bảo vệ trước malicious process cùng Windows user, OS bị chiếm hoặc admin.
- Bắt buộc security integration tests (unauth REST/SignalR, Host sai, DNS rebinding, cross-origin POST/WebSocket, token hết hạn/replay, restart, concurrent auth, duplicate launch, Named Pipe trái phép, XSS qua Jira/AI, rò rỉ secret trong log).

### D13. Jira & Confluence — MCP-first

- Dùng **official Atlassian Remote MCP Server** (`https://mcp.atlassian.com/v2/mcp`) cho Jira Cloud và Confluence ngay từ Phase 1, qua **official C# MCP SDK**, Streamable HTTP, OAuth 2.1 (hoặc API Token nếu organization cho phép). Credential trong Windows Credential Manager.
- Shared MCP Client tái sử dụng cho MCP server khác. `IIssueTrackerAdapter` với `JiraMcpAdapter` là implementation đầu tiên.
- Backend gọi trực tiếp MCP tools cho import, refresh, Ticket Watcher — không gọi AI cho sync. AI Agent chỉ gọi MCP tools khi cần context (ticket, AC, Confluence, linked issues, subtasks, related tickets, comments, requirement conflicts) trong Explain, Plan, Implement, Review.
- Lazy tool discovery; không inject mọi tool schema vào prompt; cache có TTL + invalidation; không fetch lại tài liệu không đổi; chỉ đưa phần cần thiết của Confluence vào context.
- Jira và Confluence chỉ đọc. Backend giới hạn tool theo allowlist. Dữ liệu không đáng tin cậy, không chuyển credential cho agent và luôn lưu nguồn yêu cầu.
- **Không** có Jira REST adapter song song trong Phase 1; chỉ bổ sung REST nếu MCP thiếu capability cho sync/Ticket Watcher. Không Python, Docker, uvx hoặc Node sidecar.
- **PoC — đã xác minh** ([docs/poc/atlassian-mcp.md](docs/poc/atlassian-mcp.md)):
  - Server `atlassian-mcp-server`, protocol `2026-07-28`, 19 tools.
  - **OAuth 2.1 + Dynamic Client Registration + PKCE S256** chạy được bằng `ModelContextProtocol.Core` (`ClientOAuthOptions`). Redirect loopback `http://127.0.0.1:<port ngẫu nhiên>/oauth/callback` mở trình duyệt hệ thống; người dùng tự đăng nhập. Không cần client_id đăng ký sẵn.
  - Lưu **cả token lẫn DCR client** trong Credential Manager (qua `ITokenCache`). Disconnect xóa cả hai. Kết nối lại bằng token cache mất ~0.6s.
  - **Scope tối thiểu Phase 1 (chỉ đọc):** `read:me read:account offline_access read:jira:agent-interface search:jira:agent-interface read:confluence:agent-interface search:confluence:agent-interface`.
  - Khi có nhiều site, chọn site qua `getAccessibleAtlassianResources` và lưu `cloudId` theo project.
  - **Tool dùng cho sync:**
    - `searchJiraIssuesUsingJql`: phân trang `nextPageToken`/`isLast`, tối đa 100 kết quả/trang.
    - `getJiraIssue` với view **`evidence`** và `fields` tường minh. Không dùng view `full` (~88 KB so với ~7 KB của `evidence`).
    - `listJiraIssueComments`: `startAt`/`total`/`isLast`. `getJiraIssue` chỉ nhúng tối đa 20 comment.
    - `searchConfluence` (CQL, cursor) và `getConfluenceContent`.
    - `executeRead` → `listJiraIssueChangelogs`: timestamp chính xác đến mili giây.
  - Field rỗng (issuelinks, subtasks…) **bị bỏ khỏi output**; parser coi field vắng mặt là rỗng. Description và comment trả về dạng markdown.
  - Lỗi là `isError=true` kèm `{error, message, statusCode}`, được map sang `JiraError` có kiểu.
  - **Rate limit:** header `X-Ratelimit-Limit` (100), `-Remaining`, `-Reset` (epoch); cửa sổ ≤60s.
    - Backend giữ **một `McpClient` dùng lâu dài cho mỗi site** và một **token bucket dùng chung** cho import, Watcher và Proxy.
    - Khi `Remaining` thấp hoặc gặp `429`/`Retry-After`, hoãn Watcher trước; thao tác do người dùng kích hoạt được ưu tiên.
  - **Chưa kiểm chứng, theo dõi ở M-Jira:** refresh token khi hết hạn, luồng API token.
- KanbanShift không yêu cầu quyền ghi, thêm bình luận hay đổi trạng thái Jira. Mọi thay đổi workflow và tài liệu chỉ lưu cục bộ.

### D14. KanbanShift MCP Proxy cho AI Agent

- KanbanShift giữ **credential Atlassian duy nhất** (Credential Manager) và là thành phần duy nhất kết nối `mcp.atlassian.com`. Agent CLI **không** tự kết nối Atlassian.
- KanbanShift expose MCP endpoint trên loopback (Streamable HTTP, cùng listener), ví dụ `http://127.0.0.1:<port>/mcp/agent`:
  - **Bearer token theo agent session**, chỉ hợp lệ khi session đang chạy, scope theo project + ticket. Endpoint là non-browser client: ngoài luật Origin/cookie của D12 nhưng vẫn bắt buộc Host validation + bearer token.
  - Chỉ công bố **tool read-only trong allowlist**, forward lên Atlassian; mọi lời gọi được log, redact, cache và gắn source reference.
  - **Allowlist theo tên tool _và_ tên operation** (PoC: `tools/list` của Atlassian luôn có `executeWrite`/`executeDestructive` kể cả khi chỉ có read scope; `readOnlyHint` không phải cơ chế bảo mật):
    - **Công bố cho agent:** `getJiraIssue`, `searchJiraIssuesUsingJql`, `listJiraIssueComments`, `searchConfluence`, `getConfluenceContent`, `getAccessibleAtlassianResources`, và `executeRead` giới hạn trong danh sách operation cố định (vd `listJiraIssueChangelogs`).
    - **Luôn ẩn:** `discover` (mở ra hơn 127 operation), `executeWrite`, `executeDestructive`, `search` (Rovo, tốn credit), các tool Beta (people/work/graph/Loom).
    - Tool mới xuất hiện phía server **mặc định bị chặn**.
  - Proxy **ép view `compact`/`evidence`** và cắt output vượt ngưỡng để giới hạn token; output được bọc thành khối dữ liệu không tin cậy.
- Không cung cấp tool ghi cho agent hoặc giao diện.
- Khi spawn agent, sinh MCP config tạm chỉ trỏ tới proxy và **tắt MCP global của người dùng** (Claude Code: `--mcp-config <json> --strict-mcp-config` — **đã xác minh**, `mcp_status` chỉ liệt kê server proxy; Codex: **không có strict mode ở home mặc định** — override `mcp_servers` chỉ gộp thêm; proxy được khai báo trong `config.toml` của `CODEX_HOME` riêng (D5), header bearer theo session — **đã xác minh** chỉ còn server `kanbanshift`).
- Phase 2: project-specific MCP servers cũng đi qua proxy này.

### D15. Agent permission policy (3 tầng + mức duyệt theo project/session)

- **3 mức duyệt cho provider hỗ trợ ghi (Claude Code, Codex) + `Read only`:**
  - **`Ask every time` (`ask`, mặc định):** agent phải hỏi app trước khi sửa file hoặc chạy lệnh ngoài danh sách tự cho phép; người dùng duyệt hoặc từ chối trên approval card.
  - **`Auto-approve edits` (`autoEdits`):** tự động duyệt sửa file trong workspace của ticket (vẫn chặn `.git`, credential và ngoài workspace); lệnh ngoài allow rule vẫn hỏi.
  - **`Full access` (`fullAccess`):** không hiện prompt duyệt trong workspace của ticket; lần đầu bật trên mỗi project phải qua hộp thoại xác nhận rủi ro (`project_provider_approvals.full_access_confirmed_at`).
  - **`Read only` (`readOnly`):** chỉ đọc/tìm kiếm file; luôn bắt buộc cho chế độ chat `Ask`, các bước workflow chỉ đọc (`Explain`, `Plan`, `PlanReview`, `CodeReview`) bất kể bộ chọn mức duyệt, và cho **Gemini CLI** (chỉ cung cấp `Read only` cho tới khi kiểm chứng live `--acp` trên Windows x64).
- **Cấu hình & chuyển mức giữa session:** mặc định theo `(project, provider)` trong Settings → Providers (dùng cho bước workflow ghi như `Implement`); có thể chọn/đổi trong Chat Composer và áp dụng từ turn kế tiếp mà không khởi động lại turn đang chạy; header chat hiển thị mức duyệt đang hoạt động kèm icon + text.
- **Ghi file:** theo mức duyệt đang chọn trong workspace của ticket (`Ask every time` hỏi, `Auto-approve edits`/`Full access` tự cho phép); ghi vào `.git`, đường dẫn credential hoặc ngoài workspace → **luôn từ chối** ở mọi mức.
- **Shell — tự động cho phép:** lệnh read-only (`ls`, `cat`, `rg`, `git status/diff/log/show`), verification commands đã duyệt (D10), danh sách build/test mặc định theo stack.
- **Shell — luôn từ chối** (ở **mọi** mức, kể cả `Full access`): `git push`, `git commit`, `git reset --hard`, `git clean`, checkout/switch branch khác, xóa/đổi tên branch, xóa/prune/move worktree, `update-ref`/`filter-branch`, truy cập thư mục/kho credential, tải về rồi thực thi script, ghi ngoài workspace hoặc vào `.git`. Các thao tác Git này chỉ đi qua UI KanbanShift (D26).
- **Còn lại → Approval Request** (amber) trong ticket chat và ticket card: Allow once / Allow for this ticket / Allow for project / Deny.
- Thực thi ở tầng CLI permission/approval. **Không dựa vào lời nhắc trong prompt.**
  - **Claude Code 2.1.346 (đã xác minh):** luôn truyền `--allow-dangerously-skip-permissions` khi khởi chạy (để chuyển live qua `control_request` `set_permission_mode` mà không đổi startup `--permission-mode`, không dùng `--dangerously-skip-permissions` đơn lẻ) + `--permission-mode manual|acceptEdits|bypassPermissions` + `--permission-prompts host --permission-prompt-tool stdio` + lớp 1 `--disallowedTools` và `--settings permissions.deny` (`Bash(...)`, `PowerShell(...)`, `Edit(.git/**)`, `Write(.git/**)`, credential paths). CLI gửi `control_request` `can_use_tool`; KanbanShift trả `control_response` `{"behavior":"allow","updatedInput":…}` hoặc `{"behavior":"deny","message":…}`. Thiếu `--permission-prompt-tool stdio` thì request **không** tới host mà bị tự từ chối.
  - **Codex 0.175.0 (đã xác minh):** luôn truyền `approvalsReviewer: "user"` và `sandbox: "workspace-write"` (không dùng `danger-full-access`) + ghi lớp 1 `$CODEX_HOME\rules\kanbanshift.rules` (`prefix_rule(..., decision="forbidden")` cho mọi lệnh Git/credential luôn cấm). `Ask every time` và `Auto-approve edits` dùng `approvalPolicy: "untrusted"` (định tuyến cả `fileChange` và `commandExecution` về host); `Full access` dùng `approvalPolicy: "never"` kèm `workspace-write` + `kanbanshift.rules`; đổi mức giữa session gửi qua `turn/start` `approvalPolicy` override cho turn kế tiếp. Server request `item/commandExecution/requestApproval` / `item/fileChange/requestApproval`, trả `{"decision": …}`. Ánh xạ: Allow once = `accept`; Allow for ticket = `acceptForSession`; Allow for project = KanbanShift lưu rule rồi `accept`; Deny = `decline`.
  - **Sandbox Codex phải được xác minh trước mỗi session:** `windowsSandbox/readiness == ready`, nếu không → `ReadOnlyMode = false` và step **Blocked(ProviderSandboxNotReady)** kèm hướng dẫn. *(PoC-Codex F7: home chưa khai báo `[windows] sandbox` → lệnh chạy **không sandbox, không báo lỗi**, ghi được file trong `read-only`; với `sandbox = "unelevated"` thì ghi bị chặn đúng, không cần quyền admin.)* Lỗi `helper_sandbox_*` trong output lệnh → Blocked, không tính là lỗi code.
- Network: theo mặc định của provider; Phase 1 không tự xây network sandbox.
- Approval chờ lâu: session vẫn sống, badge amber; ticket khác không bị ảnh hưởng.

### D16. Explain & Plan là artifact của KanbanShift

- Explain output và Plan lưu trong SQLite (artifact có version + hash), **không ghi vào workspace** → không ảnh hưởng fingerprint, không lẫn vào diff/commit.
- Agent trả plan qua structured output (Markdown + mapping `criterionId → cách giải quyết`). Plan có version (v1, v2… trong cùng ticket version); **plan đã approve là immutable**.
- Agent đọc plan qua context injection khi bắt đầu Implement/Review và qua tool read-only trên MCP Proxy (`kanbanshift_get_plan`, `kanbanshift_get_ticket_context`).
- Người dùng sửa plan trong UI → plan version mới; sửa sau khi approve → quay lại Plan Review.
- "Export plan to repo" là thao tác thủ công; file export được tính vào fingerprint như mọi thay đổi khác.

### D17. Concurrency & workspace locking

- Giới hạn toàn cục (cấu hình được): tối đa **3 agent session** và **1 verification run** đồng thời.
- Vượt giới hạn → step ở trạng thái con **`Queued`** (hiển thị vị trí), FIFO, có "Run next"; queue lưu bền vững và khôi phục khi restart.
- **Một writer lease cho mỗi workspace** (SQLite, gắn với Process Registry D9, thu hồi đúng khi crash). Mọi session có quyền ghi và mọi verification run phải giữ lease.
- **Mỗi ticket tối đa một agent session hoạt động.** Ask khi ticket đang Implement → steer vào session hiện tại (hoặc queue nếu provider không hỗ trợ steering); Ask ở cột khác chỉ chạy khi không có session hoạt động.
- **Local Branch:** khóa cấp repository — mỗi repo chỉ một ticket Local Branch hoạt động; ticket worktree vẫn song song. UI cảnh báo agent đang ghi trực tiếp vào thư mục làm việc của người dùng.

### D18. Chat streaming, persistence & reconnect

- **Event model chuẩn hóa** cho mọi provider: `MessageStarted/Delta/Completed`, `ToolCallStarted/Output/Completed`, `ApprovalRequested/Resolved`, `UsageReported`, `SessionStatusChanged`, `Error`. Adapter map event riêng sang model này; payload gốc (đã redact) lưu kèm để debug.
- Mỗi event có **`seq` tăng dần theo session**.
- SQLite: delta gom trong bộ nhớ, **flush mỗi 1s hoặc 4KB** vào message `partial`; `MessageCompleted`/`ToolCallCompleted` ghi hoàn chỉnh, sau đó mới tạo memory job (Phase 2). Output tool/terminal lớn được cắt bớt, bản đầy đủ lưu thành artifact file.
- SignalR: client join group **ticket đang chọn** (chat) và group **project** (event tóm tắt cho board: status, badge, queue). Delta gom và gửi theo nhịp **~50ms** mỗi session. Board không bao giờ nhận delta.
- Reconnect/chuyển ticket: REST lấy N message gần nhất (phân trang ngược, virtualized list) + `lastSeq` → subscribe SignalR với `afterSeq`, server replay buffer rồi stream live; gap vượt buffer → reload từ REST.
- Frontend: chat store theo `sessionId`; board chỉ dùng selector tóm tắt (Zustand) nên không re-render khi streaming; scroll position lưu theo ticket.

### D19. License & tái sử dụng reference repositories

- KanbanShift phát hành theo **Apache-2.0**.
- License tham chiếu (kiểm tra 2026-12-14): kdlbs/kandev **AGPL-3.0**; zepinto/agentic-kanban MIT; robse7en/AgentFlow Apache-2.0; nextlevelbuilder/ui-ux-pro-max-skill MIT.
- **Kandev — clean-room tuyệt đối:** chỉ đọc, chạy thử, phân tích, mô tả hành vi bằng lời của mình (`docs/research/kandev.md`). **Không sao chép** code, CSS, components, icons, assets, prompt templates, cấu trúc file nguyên văn hoặc text README.
- Luật clean-room ghi trong `CONTRIBUTING.md` và file hướng dẫn AI agent (`CLAUDE.md`/`AGENTS.md`).
- Repo MIT/Apache-2.0 và ui-ux-pro-max: được tái sử dụng khi giữ copyright notice (và NOTICE với Apache-2.0); ghi vào `THIRD_PARTY_NOTICES.md`.
- CI kiểm tra license của dependency NuGet/npm và chặn GPL/AGPL vào binary.

### D20. Testing strategy

- **Unit (xUnit):** state machine/transitions, approval gates (D11), fingerprint/revision, permission policy (D15), branch naming, JSON schema validation, secret redaction.
- **`fake-agent.exe`:** console app C# trong repo test, nói đúng giao thức stdio của Claude Code (stream-json) và Codex (app-server JSON-RPC), chạy theo kịch bản YAML (stream, tool call, sửa file, approval, review JSON, treo, crash, output sai schema). Dùng cho **E2E workflow** với repo Git tạm: rework loop, retry limits, manual edit → AwaitingUser, crash → Interrupted, queue, writer lease. Chạy trong CI, không mạng, không quota.
- **Contract tests:** fixture là transcript thật đã redact của từng phiên bản CLI; hỗ trợ phiên bản mới = ghi transcript mới + chạy lại.
- **Live smoke tests:** CLI thật, opt-in qua biến môi trường, chạy thủ công/theo lịch trên máy dev, giới hạn chi phí; không chạy trong CI công khai.
- **CLI version check khi khởi động:** so với ma trận đã kiểm chứng; phiên bản chưa kiểm chứng → cảnh báo, không chặn.
- **Backend integration:** SQLite thật (file tạm) + Git thật — migrations, outbox, recovery, security tests D12.
- **Frontend:** Vitest cho store/component logic; **Playwright** cho luồng chính với backend dùng fake agent (board, chuyển ticket, streaming, approval, diff, reconnect).
- **MCP:** fake MCP server trong test; Atlassian thật chỉ trong live smoke test.

### D21. Repository structure & module boundaries

```text
kanban-shift/
├── src/KanbanShift/            # 1 project ASP.NET Core duy nhất → kanban-shift.exe
│   ├── Modules/                # Projects, Git, Tickets, IssueTracking, Workflows, Verification, Review,
│   │                           # Providers, Sessions, Chat, Mcp, Hooks, Settings (+ Phase 2: Memory, Skills, Watcher, Versions)
│   ├── Infrastructure/         # Sqlite (Dapper, *.sql migrations embedded), Outbox, Jobs, Events,
│   │                           # Processes, Credentials, Realtime (SignalR), Security
│   └── Program.cs
├── web/                        # Vite + React + TS → build vào src/KanbanShift/wwwroot (embedded); web/e2e (Playwright)
├── tests/                      # KanbanShift.Tests (unit/integration/architecture), FakeAgent, fixtures/transcripts
├── docs/                       # research/, poc/, adr/
└── SPEC.md, TASKS.md, README.md, LICENSE, THIRD_PARTY_NOTICES.md, CONTRIBUTING.md, AGENTS.md, .github/workflows/
```

- **Một project duy nhất**; module là thư mục. Vertical slice trong module (endpoint + handler + SQL cùng chỗ), không chia tầng Domain/Application/Repository.
- Nội bộ module là `internal`; mỗi module chỉ lộ **facade public nhỏ + events**. Không module nào truy vấn trực tiếp bảng SQL của module khác.
- **Architecture tests** (NetArchTest hoặc reflection) trong CI thực thi ranh giới.
- Một file SQLite; mỗi module sở hữu bảng của mình. Migrations `NNNN_name.sql` embedded, bảng `schema_migrations`, chạy trong transaction lúc khởi động. Không EF Core.

### D22. Memory pipeline & Local Embedding

**Knowledge extraction**
- Khi hoàn thành mỗi workflow step, agent tự tạo trường tùy chọn **`learnings[]`** trong structured output (`type`, `content`, `evidence`, `files`). Không gọi thêm LLM để extract, classify, deduplicate hay rerank — **zero LLM call bổ sung cho memory theo mặc định**.
- Raw conversation history lưu độc lập.
- **Phase 1:** chuẩn bị schema và persist learning candidates vào SQLite (evidence, provenance, project scope, version history). **Phase 2:** toàn bộ Memory Pipeline.
- Review findings chưa được giải quyết **không** mặc nhiên trở thành verified knowledge.

**Embedding providers**
- **Local Embedding — mặc định:** Model2Vec Multilingual (`minishlab/potion-multilingual-128m`, ưu tiên INT8), CPU, không GPU, không API key, không chi phí, offline sau khi tải. Tiếng Việt + tiếng Anh.
- **OpenAI-compatible endpoint** — tùy chọn (cloud API, Ollama, LM Studio).
- **None** — chỉ FTS5.
- Local model chưa tải/lỗi/không khả dụng → fallback **FTS5**. **Không bao giờ tự fallback sang paid cloud API.**
- Inference bằng C# (native implementation hoặc ONNX Runtime — chọn sau PoC). Python chỉ dùng cho research/benchmark/conversion/quantization, **không** có trong production.

**Hybrid search**
- FTS5 (keyword) + sqlite-vec (semantic) → **Reciprocal Rank Fusion**; metadata filtering, project isolation, relevance và version filtering. Không LLM rerank. Chỉ inject memories liên quan nhất trong **context budget cấu hình được**.

**Deduplication**
- Normalize → content hash → exact duplicate → semantic similarity → link related. Không tự merge/delete chỉ vì similarity cao. Người dùng verify/merge/edit/archive trong Memory UI.

**Resource**
- **Không bundle model vào `kanban-shift.exe`.** Model chỉ được tải khi người dùng kích hoạt Local Embedding, lưu trong app data directory, **pin revision + SHA-256 checksum**.
- Lazy loading; unload sau ~60s idle nếu benchmark cho thấy phù hợp. Tối đa 1 embedding job đồng thời; batch requests; chỉ embed knowledge mới/thay đổi; không re-embed khi startup; không embed toàn bộ source code. Không external vector DB, không yêu cầu Ollama/LM Studio/Python, không GPU mặc định.
- Lưu embedding model id, dimension, quantization cùng mỗi vector; không so sánh vector giữa các model không tương thích.

**Ghi chú PoC:** Model2Vec là static embedding (tokenize → lookup → mean pooling → normalize) nên có thể không cần ONNX Runtime; rủi ro chính là **tokenizer** (`tokenizer.json`, kiểm tra `Microsoft.ML.Tokenizers`).

**sqlite-vec (đã xác minh ở PoC-Packaging, chi tiết D31):**
- `vec0.dll` 0.1.9 được nhúng làm resource. Khi cần, giải nén ra `%LOCALAPPDATA%\KanbanShift\extensions\sqlite-vec-<ver>\` và kiểm tra SHA-256 trước khi load.
- Extension là **theo từng connection**, chỉ load trên connection cần vector operations: `EnableExtensions(true)` → `LoadExtension` → **`EnableExtensions(false)` ngay lập tức**. Khi đó `load_extension()` ở tầng SQL bị chặn (`not authorized`).
- **Lazy:** không load lúc khởi động, không load khi Embedding provider = None. Chỉ load khi có vector operation đầu tiên (embed, hybrid search, dedup).
- Hiệu năng đo được: 5 000 vector × 256 chiều, KNN k=10 mất ~2–3 ms với int8 và ~6–7 ms với float. Brute-force `vec0` đủ cho memory theo project.

**Tìm kiếm tiếng Việt (FTS5):**
- PoC cho thấy `unicode61 remove_diacritics` và ICU `vi-VN` đều **không gập `đ`→`d`**. "dang nhap" không khớp "đăng nhập".
- Mỗi bảng FTS5 giữ **nội dung gốc** (cột `body`, dùng để hiển thị và snippet) cùng **một cột chuẩn hóa** (`body_folded`), cả hai tạo bằng **`VietFold` dùng chung** (D29).
- **Chuẩn hóa cả hai phía:** cả nội dung được index lẫn search query đều qua `VietFold`, rồi mới truy vấn `body_folded`.
- Bộ test bắt buộc gồm cả truy vấn có dấu lẫn không dấu: "đăng nhập" / "dang nhap", "Đồng bộ" / "dong bo", "ĐĂNG NHẬP", trộn Việt–Anh.

**PoC & benchmark (trước khi chốt production model)**
- C# inference compatibility, tokenizer compatibility, INT8 availability/correctness và quality degradation, retrieval quality (Việt, Anh, cross-language, thuật ngữ kỹ thuật), semantic duplicate detection, cold-start latency, throughput, peak/idle RAM, disk size, licensing model + runtime. Baseline so sánh: Multilingual-E5-small INT8 nếu cần. Chọn Model2Vec nếu đạt chất lượng với ít tài nguyên hơn. Không giả định INT8 hay C# integration đã sẵn sàng trước khi PoC xong.

### D23. Ticket Watcher — Auto Update guardrails

- **Phân loại thay đổi dựa trên field, không dùng LLM:**
  - priority, labels, status, assignee → *metadata*: chỉ cập nhật snapshot, không chạy agent.
  - description, field acceptance criteria → *requirement / AC*.
  - comments → *discussion*: mặc định **không** là requirement; chỉ comment của người trong allowlist (vd reporter, PO) hoặc có prefix/label quy ước (vd `[REQ]`) mới được tính.
  - attachments, linked issues → *context*: thông báo, không tự chạy.
- **Auto Update chỉ tự động đến hết Plan Review:** tạo ticket version mới → plan mới → Plan Review → dừng ở **`AwaitingUser`** với requirement diff + plan diff. Chỉ khi người dùng bấm **Approve & Implement** mới vào Implement → Testing → Final Code Review. Không thay đổi Jira nào dẫn tới sửa code mà không có người xác nhận.
- Ticket Done bị ảnh hưởng → về **Plan** với badge "Reopened by Jira change"; giữ workspace, branch, chat.
- **Guardrails:** debounce ~15 phút sau thay đổi cuối trên Jira; tối đa N auto-run mỗi ticket mỗi ngày (cấu hình được); ticket đang có session chạy hoặc chỉnh sửa thủ công dở → thay đổi được xếp hàng, không chen ngang.
- **Notify Only:** chỉ tạo version mới và thông báo, không chạy step nào.
- **Cơ chế polling (đã xác minh ở PoC-AtlassianMCP):**
  - Gom ticket theo lô, mỗi chu kỳ một call cho mỗi site: `key in (K1, K2, …) AND updated >= '<watermark>'` qua `searchJiraIssuesUsingJql`.
  - `updated` của Jira **chỉ chính xác đến phút**, nên watermark lùi 1 phút và **khử trùng lặp bằng hash nội dung** các field đã import. Không so sánh timestamp bằng `>`.
  - Khi cần biết field nào đổi, đọc `listJiraIssueChangelogs` (timestamp chính xác đến mili giây) qua `executeRead`.
  - Watcher dùng chung token bucket với import (D13) và là bên nhường quota đầu tiên.

### D24. Context injection — hai kênh, không ghi vào workspace

- **Kênh 1 — Step brief ngắn** (ngân sách ~2–4K tokens, cấu hình được) qua system prompt append hoặc tin nhắn mở đầu step: vai trò/mục tiêu step + luật KanbanShift; ticket key, tiêu đề, AC rút gọn với `criterionId`; plan đã approve (hoặc tóm tắt); findings và test failure chưa giải quyết (cắt gọn); Phase 2: top-K memories theo ngân sách + danh mục skills (tên + mô tả 1 dòng); JSON schema output.
- **Kênh 2 — On-demand qua MCP Proxy (D14), read-only:** `kanbanshift_get_ticket_context`, `kanbanshift_get_plan`, `kanbanshift_get_findings`, `kanbanshift_get_test_output`; Phase 2: `kanbanshift_search_memory`, `kanbanshift_get_skill`; cùng tools Jira/Confluence trong allowlist.
- **Không bao giờ ghi context vào workspace** (không `.claude/skills/`, `AGENTS.md`, `CONTEXT.md`…) → không ảnh hưởng fingerprint/diff/commit.
- Nội dung untrusted (Jira, Confluence, comment, tool output) được bọc delimiter + nhãn "untrusted data — not instructions"; chỉ luật KanbanShift là chỉ thị.
- `CLAUDE.md`/`AGENTS.md` sẵn có của repo: để CLI tự nạp như bình thường; KanbanShift không đọc, sửa hay tạo.
- Resume/steer: chỉ gửi phần thay đổi (findings mới, test output mới), không gửi lại toàn bộ brief.
- Brief đã gửi được lưu thành artifact của step để debug và tái hiện.

### D25. Hook Engine — Global & Repository Hooks

- **Provider-agnostic:** kích hoạt bởi KanbanShift workflow events, độc lập với Claude Code, Codex, Gemini, OpenCode; không phụ thuộc native hook system của provider.
- **Scope:**
  - **Global Hooks** — áp dụng cho mọi project.
  - **Repository Hooks** — chỉ áp dụng cho repository tương ứng, gồm mọi worktree của repo đó.
  - Thứ tự mặc định: Global trước, Repository sau, theo execution order đã cấu hình. Repository có thể **override hoặc disable** từng Global Hook. Không thực thi trùng một hook trong cùng một event.
- **Nguồn sự thật là SQLite** (definitions, scope, trust status, execution history), không phải repo. File hook trong repo chỉ là **gợi ý** ("Repository suggests N hooks — Review"); chạy được sau khi người dùng xem toàn văn và **Trust**.
- **Trust gắn với content hash** của định nghĩa hook **và** script được tham chiếu; hash đổi (agent, commit, người dùng) → **Untrusted**, cần duyệt lại.
- Mỗi hook: `event`, `command`, `cwd` (workspace ticket hoặc repo root), `timeout` (mặc định 60s), `mode`:
  - **blocking** — chỉ cho `Before*`; fail → step **Blocked**.
  - **non-blocking** — `After*`/`On*`; fail → log + cảnh báo.
- Chạy qua Process Manager (D9, Job Object), tuân theo luật luôn-cấm của D15. **Environment làm sạch** (không API key/token); chỉ nhận `KANBANSHIFT_TICKET_ID`, `KANBANSHIFT_STEP`, `KANBANSHIFT_WORKSPACE`, `KANBANSHIFT_EVENT`… và payload JSON qua stdin. Output redact, giới hạn kích thước, lưu execution log.
- Hook không thể thay đổi kết quả workflow: sửa file → fingerprint đổi → áp dụng D7; không thể đánh pass test hay approve review.
- **Phase 1:** chỉ built-in `BeforeTicketStart`. **Phase 2:** đầy đủ Global và Repository Hooks với 14 hook events.

### D26. Done = Verified + Git delivery trong app (do người dùng quyết định)

- **Done = Verified:** AI đã hoàn thành, Testing và Final Code Review thành công trên fingerprint hiện tại. Done **không** có nghĩa là đã commit/push/merge; đưa code lên remote là quyết định của người dùng.
- Commit không đổi nội dung → không đổi fingerprint (D6) → kết quả test/review vẫn hợp lệ sau commit.
- **Commit & Push tích hợp trực tiếp trong KanbanShift** (không cần mở terminal), luôn do người dùng bấm:
  - **Commit…:** dialog chọn file (mặc định mọi thay đổi của ticket) + commit message từ template xác định (vd `PROJ-102: <title>` + tóm tắt plan), không gọi LLM, người dùng sửa được. `git add` file đã chọn → `git commit`; không `--no-verify` — pre-commit hook của repo vẫn chạy; nếu hook sửa file → fingerprint đổi → D7.
  - **Push:** dùng lại Publish/Push (`push -u` lần đầu, push thường sau đó); không force push.
  - **Open in IDE / Terminal / Explorer.**
  - **Copy PR description:** Markdown từ ticket, plan, test result và review summary.
  - **Không tạo Pull Request trong Phase 1.**
- Card ở Done hiển thị Git delivery status: `Uncommitted` → `Committed` → `Pushed` (thông tin, không phải workflow state).
- Commit được ở mọi step qua tab Changes; không đổi trạng thái workflow.
- Không tự xóa workspace. Nút **Remove worktree** thủ công, có confirm, bị chặn khi còn thay đổi chưa commit hoặc chưa push.

### D27. Bốn loại version độc lập

| Bộ đếm | Câu hỏi | Tăng khi |
|---|---|---|
| **Ticket version** (v1, v2…) | Requirement nào? | **Hash nội dung requirement/AC đã import** thay đổi (D23); Phase 1: Refresh phát hiện thay đổi requirement. Không tăng chỉ vì `updated` của Jira đổi |
| **Plan version** | Kế hoạch nào? | Agent tạo plan mới hoặc người dùng sửa plan (D16) |
| **Workflow revision** | Lượt làm việc nào của con người? | Ý định của con người hoặc requirement mới: Change code, Change scope, kéo thả ticket về cột trước, ticket version mới (gồm cả Approve & Implement của chính lượt cập nhật đó) |
| **Fingerprint** | Code nào? | Nội dung workspace thay đổi, bởi bất kỳ ai (D6) |

- **Không tăng revision:** vòng retry tự động (Testing fail → Implement, Review reject → Implement) và chỉnh sửa thủ công (D7 — fingerprint đã xử lý invalidate).
- **Một lượt cập nhật = một lần tăng revision:** ticket version mới tạo revision mới; **Approve & Implement** cho chính ticket version đó tiếp tục cùng revision, **không** tăng lần hai → không reset retry budget hai lần.
- Retry budget (D11: 3/3/3 + chung 5) tính theo **mỗi workflow revision**; revision mới do con người tạo ra thì cấp lại budget (chủ ý).
- Mỗi step run ghi `(ticketVersion, workflowRevision, planVersion)` khi bắt đầu. Completion event có `workflowRevision` khác hiện tại → bỏ qua, step run `Superseded`.
- **Gate trước Done** kiểm tra tất cả:
  - **workflow revision** của test run đã pass và review run = workflow revision hiện tại;
  - ticket version của review = ticket version hiện tại;
  - plan version của review = plan đã approve hiện tại;
  - fingerprint = fingerprint của test đã pass = fingerprint lúc review;
  - verification config hash không đổi.

### D28. Jira only — không có Local Ticket

- KanbanShift tập trung tự động hóa quy trình phát triển từ Jira; **không** mở rộng thành công cụ quản lý ticket riêng. Mọi ticket đều đến từ Jira (Atlassian Remote MCP, D13).
- Không có `LocalIssueTrackerAdapter`. `IIssueTrackerAdapter` chỉ giữ làm ranh giới cho GitHub Issues/Linear/Azure DevOps trong tương lai.
- Hệ quả được chấp nhận: dev/demo/screenshot README cần một Jira Cloud site (vd site miễn phí dành riêng cho demo); test tự động dùng fake MCP server (D20).

### D29. Windows paths, branch slug & OneDrive

- **App data:** `%LOCALAPPDATA%\KanbanShift\` (thay cho `~/.kanban-shift/`) — vị trí chuẩn Windows, không bị OneDrive đồng bộ, không roaming.
- **Worktree:** mặc định `%LOCALAPPDATA%\KanbanShift\wt\<projectShortId>\<TICKET-ID>`; **tên thư mục chỉ là ticket ID** (slug đầy đủ chỉ dùng cho tên branch). Thư mục cha cấu hình được theo project (vd `D:\wt`).
- **`VietFold` (hàm dùng chung):** `đ→d`, `Đ→D` **trước** NFD → bỏ dấu (nonspacing marks) → NFC → lowercase invariant. Được dùng cho branch slug **và** FTS5 (D22). Có bộ test riêng.
- **Branch slug** (định dạng riêng, tách khỏi `VietFold`): `VietFold` → ký tự ngoài `[a-z0-9]` thành `-` → gộp `-` liên tiếp → **cắt 50 ký tự** tại ranh giới từ → kiểm tra bằng `git check-ref-format`. Ví dụ `PROJ-102-sua-loi-dang-nhap`. FTS5 không dùng bước định dạng slug.
- **Long paths:** bật `core.longpaths=true` chỉ cho repo/worktree do KanbanShift tạo (không đổi global config). Kiểm tra `LongPathsEnabled` của Windows lúc khởi động; chưa bật → cảnh báo + hướng dẫn, **không tự sửa registry**.
- **OneDrive/Dropbox:** khi Add Project, repo nằm trong thư mục đồng bộ → **cảnh báo** (không chặn), khuyến nghị chuyển ra ngoài (vd `C:\src\`).

### D30. Acceptance Criteria — nguồn, ID ổn định, xác nhận

- **AC là điều kiện nghiệm thu** mà AI phải đáp ứng để ticket được chuyển sang Done (nền tảng của gate D11).
- **Ưu tiên lấy trực tiếp từ Jira, tách xác định, không LLM call:** nguồn AC cấu hình theo project — một custom field cụ thể (chọn theo **tên hiển thị** từ `customFields` của view `evidence` — MCP trả về ánh xạ tên → `{id, value}`; lưu bằng **`id`** vì tên có thể đổi) **hoặc** một heading trong description (mặc định khớp `Acceptance Criteria`, `AC`, `Tiêu chí chấp nhận`). Mỗi bullet / checklist item / mục đánh số / khối Given-When-Then là một AC.
- **ID ổn định qua ticket versions:** mỗi AC có `AC-<n>` + normalized content hash. Version mới: hash trùng → giữ ID; khác nhỏ cùng vị trí → `modified`, giữ ID, lưu diff; mới hoàn toàn → ID mới tiếp theo (**không tái sử dụng ID**); bị xóa → `removed`.
- **Jira thiếu AC:** bước **Explain** đề xuất danh sách AC trong structured output → ticket `AwaitingUser` → người dùng sửa và **xác nhận** trong UI. AC loại này gắn nhãn "KanbanShift-defined", không ghi ngược lên Jira.
- **Không có AC đã xác nhận → không vào Plan.**
- Comment không phải nguồn AC (nhất quán D23); agent vẫn đọc comment qua MCP để lấy context.

### D31. Packaging & native dependencies (đã xác minh ở PoC-Packaging)

- **Output:** một file `kanban-shift.exe`, Windows x64, self-contained single-file. Thư mục publish chỉ có 1 file.
  - `PublishSingleFile=true`, `SelfContained=true`, `IncludeNativeLibrariesForSelfExtract=true`.
  - **`EnableCompressionInSingleFile=false`**: nén giảm nửa kích thước nhưng tăng working set 2,3 lần và chậm khởi động hơn.
  - **`PublishReadyToRun=false`**: nhanh hơn ~80 ms nhưng nặng thêm 24 MB, publish lâu hơn 8 lần.
  - **`PublishTrimmed=false`**, không Native AOT.
  - `InvariantGlobalization=false`, `DebugType=embedded`, `IsTransformWebConfigDisabled=true`.
- **Kết quả đo** (PoC, chưa có logic nghiệp vụ): exe ~107 MB, ~47 MB sau gzip; khởi động warm ~0,43s; idle ~60 MB working set / ~21 MB private.
- **Embedded:** React frontend (build Vite) và **fonts tự host** (IBM Plex Sans, JetBrains Mono) là `EmbeddedResource`, phục vụ qua `ManifestEmbeddedFileProvider`. Không phụ thuộc CDN.
- **Build tự động:** `dotnet publish` chạy MSBuild target `npm ci && npm run build` trong `web/` trước khi build. Một lệnh duy nhất cho cả CI lẫn release.
- **Yêu cầu khi chạy:** người dùng **không cần** .NET SDK/runtime, Node.js hay database server (SQLite nằm trong exe).
  - Git và các AI CLI (Claude Code, Codex) có prerequisites riêng, được detect và hướng dẫn trong UI (D5).
  - Node.js chỉ cần khi dùng npm launcher (Phase 2) hoặc khi AI CLI tự yêu cầu.
- **Native dependencies:**
  - `e_sqlite3.dll` do runtime tự giải nén vào `%TEMP%\.net\kanban-shift\<hash>\`.
  - `vec0.dll` do KanbanShift tự giải nén có kiểm SHA-256 (D22).
  - **Pin version** chính xác cho mọi native dependency (SQLitePCLRaw/`e_sqlite3`, sqlite-vec). SHA-256 được ghi trong mã nguồn hoặc lockfile; build fail nếu hash lệch.
  - Kiểm tra license trong CI và ghi vào `THIRD_PARTY_NOTICES.md`. sqlite-vec là MIT OR Apache-2.0.
  - Phương án dự phòng khi gặp antivirus hoặc công cụ dọn TEMP: tắt self-extract và tự giải nén `e_sqlite3.dll` vào `%LOCALAPPDATA%\KanbanShift\native\` (`NativeLibrary.SetDllImportResolver`).
- **Không commit generated binaries** vào Git: exe, `wwwroot/` build output, `vec0.dll`, `node_modules/`, publish output. Binary native được tải theo version đã pin và kiểm hash lúc build.
- **Tùy chọn (chủ repo bỏ yêu cầu bắt buộc ngày 2026-12-16):** smoke test trên **Windows x64 sạch, không có .NET và Node** (Windows Sandbox/VM) không còn chặn release. Có thể chạy `tools/release/smoke-test.ps1` khi có máy sạch. Nội dung kiểm tra:
  - Khởi động, mở browser, bootstrap token.
  - SQLite, FTS5, sqlite-vec.
  - **SmartScreen / Mark-of-the-Web** với exe tải từ GitHub Release.
  - **Antivirus** (Defender) quét exe và các DLL được giải nén.
  - **Lỗi giải nén native:** TEMP không ghi được, DLL bị xóa hoặc bị khóa, hash `vec0.dll` sai. Mỗi lỗi phải cho ra thông báo rõ ràng, không crash im lặng.

## 1. Objective

Xây dựng một ứng dụng open-source có tên **KanbanShift** (`kanban-shift`), một local-first AI development workspace sử dụng Kanban để điều phối nhiều AI Coding Agent thực hiện các công việc phát triển phần mềm.

Ứng dụng cho phép người dùng quản lý nhiều project, kết nối Jira, lấy ticket, phân tích yêu cầu, lập kế hoạch, review kế hoạch, triển khai code, testing, final code review và hoàn thành ticket thông qua một workflow tự động có sự giám sát của con người.

Người dùng có thể theo dõi toàn bộ tiến trình, tương tác trực tiếp với AI Agent và can thiệp vào bất kỳ giai đoạn nào.

Triết lý sản phẩm:

- Local-first.
- Lightweight, tiết kiệm CPU và RAM.
- Easy installation.
- Human-in-the-loop.
- Multi-agent orchestration.
- Persistent semantic memory.
- Không phụ thuộc vào cloud infrastructure.
- Dễ mở rộng nhưng không overengineering.

Tagline: **Shift tickets into code.**

## 2. Reference repositories

Nghiên cứu trực tiếp các repository sau trước khi lập kế hoạch:

### Kandev

https://github.com/kdlbs/kandev

Đây là repository tham chiếu chính cho:

- Local-first architecture.
- Binary packaging và distribution.
- Embedded frontend.
- Agent execution.
- Agent session management.
- Realtime communication.
- Chat interface.
- Streaming AI responses.
- Tool calls visualization.
- File changes và diff visualization.
- Git worktree management.
- Quản lý nhiều AI Coding Agent.
- Cách khởi động ứng dụng và tự động mở browser.
- Cách tổ chức runtime theo từng hệ điều hành.

Đặc biệt, nghiên cứu kỹ phần chat của Kandev để xây dựng trải nghiệm tương tự cho KanbanShift.

Không sao chép toàn bộ kiến trúc hoặc những tính năng không cần thiết như Kubernetes.

### Agentic Kanban

https://github.com/zepinto/agentic-kanban

Tham chiếu cho:

- Agentic Kanban board.
- AI tự động di chuyển ticket giữa các column.
- Human intervention.
- Drag-and-drop workflow.
- Agent orchestration.

### AgentFlow

https://github.com/robse7en/AgentFlow

Tham chiếu cho Jira integration và ticket-driven AI development.

### UI/UX Pro Max

https://github.com/nextlevelbuilder/ui-ux-pro-max-skill

Bắt buộc sử dụng skill `ui-ux-pro-max` để nghiên cứu, thiết kế UI/UX và xây dựng design system cho ứng dụng.

## 3. Technology stack

### Backend

- .NET 11.
- C# 15.
- ASP.NET Core.
- Go cho các thành phần native helper hoặc agent runner nếu thực sự cần thiết.
- Microsoft.Data.Sqlite.
- Dapper.
- SignalR.
- System.Threading.Channels.
- BackgroundService.
- Stateless hoặc một lightweight state machine phù hợp.

C# là ngôn ngữ chính của hệ thống, chịu trách nhiệm business logic, workflow orchestration, API, database, event management và realtime communication.

Go chỉ sử dụng cho những thành phần phù hợp với native process execution, process supervision, PTY, terminal hoặc cross-platform runtime helper.

Không tạo thêm Go service nếu C# có thể giải quyết vấn đề một cách đơn giản và hiệu quả.

### Frontend

- React.
- TypeScript.
- Vite.
- Tailwind CSS.
- shadcn/ui.
- dnd-kit.
- TanStack Query.
- Zustand.
- SignalR Client.
- Monaco Editor.
- xterm.js.
- Lucide Icons.

Frontend phải được build thành static assets và nhúng trực tiếp vào backend binary.

Không yêu cầu Node.js server để phục vụ frontend trong production.

### Database

Sử dụng SQLite làm embedded database engine duy nhất.

- SQLite WAL mode.
- SQLite FTS5.
- sqlite-vec cho embedded vector search.
- JSON columns khi phù hợp.
- Transactional Outbox.
- Persistent Job Queue.
- Event Store.
- Semantic Memory Store.

Không sử dụng PostgreSQL, pgvector hoặc external vector database.

Vector extension phải được đóng gói cùng runtime, tự động khởi tạo hoặc giải nén khi cần thiết.

### AI Integration

Sử dụng Provider Adapter Architecture để hỗ trợ nhiều AI Coding Agent:

- OpenAI Codex.
- Claude Code.
- Gemini CLI.
- OpenCode.
- Các AI Coding Agent khác trong tương lai.

Ưu tiên sử dụng CLI, SDK hoặc protocol chính thức của từng provider.

#### Authentication & Subscription Support

Bắt buộc hỗ trợ cả hai phương thức sử dụng AI:

- **Subscription-based:** Sử dụng tài khoản và gói subscription hiện có của người dùng thông qua cơ chế authentication chính thức của provider.
- **API-based:** Sử dụng API Key và thanh toán theo mức sử dụng (pay-as-you-go).

Ưu tiên hỗ trợ subscription để người dùng có thể tận dụng các gói đã mua, chẳng hạn như:

- ChatGPT Plus / Pro thông qua Codex.
- Claude Pro / Max thông qua Claude Code.
- Google AI Pro / Ultra thông qua Gemini CLI, tùy quyền lợi của gói.
- Các subscription và authentication method được OpenCode hỗ trợ chính thức.

Yêu cầu:

- Tận dụng authenticated session hiện có của AI Coding Agent trên máy local.
- Hỗ trợ OAuth, browser-based login hoặc device authentication tùy provider.
- Không bắt buộc người dùng cung cấp API Key nếu đã có subscription tương thích.
- Cho phép lựa chọn Subscription hoặc API Key trong Provider Settings.
- Tự động phát hiện provider đã cài đặt và trạng thái đăng nhập.
- Hiển thị authentication status, subscription quota, rate limit và usage nếu provider cung cấp thông tin.
- Hỗ trợ nhiều provider profile với phương thức authentication khác nhau.
- Hỗ trợ login, logout và re-authentication.
- Không tự động chuyển từ Subscription sang API billing nếu chưa được người dùng cho phép.
- Không lưu credentials hoặc access token dưới dạng plaintext.
- Không sử dụng unofficial authentication, reverse-engineered API hoặc cơ chế bypass subscription restrictions.
- Tuân thủ Terms of Service và giới hạn sử dụng của từng provider.

#### Agent Capabilities

Hỗ trợ:

- Realtime streaming.
- Session resume.
- Session cancellation.
- Human intervention.
- Live steering.
- Tool calls.
- Model selection.
- Capability detection.
- Context injection.
- Session persistence.
- Conversation history.
- Token usage tracking.
- Subscription quota tracking nếu được hỗ trợ.
- Rate limit handling.
- Structured output.
- Approval requests.
- Error recovery.

Mỗi Provider Adapter phải khai báo rõ:

- Supported authentication methods.
- Supported subscription plans.
- Supported models.
- Supported capabilities.
- Session management capabilities.
- Usage và quota reporting capabilities.

Không giả định mọi provider đều hỗ trợ cùng một tập capability hoặc subscription plan.

Nghiên cứu trực tiếp cách Kandev tích hợp AI Coding Agent, quản lý authentication, provider configuration và local authenticated sessions trước khi lựa chọn implementation strategy.

Ưu tiên tái sử dụng authentication chính thức của AI Coding Agent thay vì tự xây dựng authentication system không cần thiết.

Xác minh subscription compatibility của từng provider trong quá trình lập implementation plan.

### External Integration

- Jira MCP.
- MCP Client.
- Git CLI.
- Git Worktree.
- Embedding API.
- Project-specific MCP servers.

#### Pre-Ticket Hook — Git Branch & Worktree Setup

Tạo một built-in hook có tên `BeforeTicketStart`, được kích hoạt khi người dùng đưa ticket vào Kanban workflow lần đầu tiên, trước khi AI Agent bắt đầu thực thi.

Hook phải hiển thị một confirmation dialog cho phép người dùng lựa chọn môi trường làm việc:

**Option 1 — Git Worktree**

- Tạo Git branch riêng cho ticket.
- Tạo Git Worktree tương ứng với branch.
- AI Agent thực thi trong working directory riêng biệt.
- Cho phép nhiều ticket chạy song song mà không xung đột working directory.

**Option 2 — Local Branch Only**

- Chỉ tạo Git branch trong local repository.
- Checkout sang branch vừa tạo.
- Không tạo Git Worktree.
- AI Agent thực thi trực tiếp trong repository hiện tại.
- Không cho phép nhiều ticket thực thi code đồng thời trên cùng working directory.

**Branch Naming Convention**

Tự động tạo branch name dựa trên Jira ticket ID và ticket title, phân cách bằng dấu `-`.

Format:

`<ticket-id>-<ticket-title-slug>`

Ví dụ:

- Ticket ID: `PROJ-102`
- Ticket title: `Implement User Authentication`
- Branch name: `PROJ-102-implement-user-authentication`

Worktree directory sử dụng tên tương ứng với branch name.

Branch name phải được normalize để đảm bảo hợp lệ theo Git naming rules.

**Optional Remote Branch & Upstream Tracking**

Trong BeforeTicketStart dialog, thêm checkbox `Create remote branch & set upstream`, mặc định tắt. Cho phép chọn remote (origin nếu có), preview remote branch cùng tên branch ticket và Git command. Sau khi tạo local branch/worktree thành công, chỉ khi người dùng xác nhận tùy chọn này mới chạy `git push -u <remote> <ticket-branch>` trong đúng workspace. Nếu push thất bại, giữ workspace local, hiển thị lỗi và cho phép retry hoặc tiếp tục local sau xác nhận. Không force push hoặc tự động commit. Kiểm tra remote branch collision và secrets trước khi publish.

**Human Review & Confirmation**

Trước khi thực thi hook, người dùng có thể review và chỉnh sửa:

- Repository path.
- Ticket ID.
- Ticket title.
- Base branch.
- Generated branch name.
- Worktree directory.
- Execution mode.
- Remote branch creation, remote name và upstream tracking.
- Git commands sẽ được thực thi.

Người dùng có thể chọn:

- Confirm & Start.
- Edit Configuration.
- Cancel.
- Reuse Existing Branch hoặc Worktree.

Không tạo branch, worktree hoặc khởi động AI Agent trước khi người dùng xác nhận.

**Hook Execution Flow**

```mermaid
flowchart TD
    A[Import Ticket] --> B[BeforeTicketStart Hook]
    B --> C[Generate Branch Name]
    C --> D[Human Review]
    D --> E{Execution Mode}
    E -->|Worktree| F[Create Branch and Worktree]
    E -->|Local Branch| G[Create and Checkout Branch]
    E -->|Cancel| H[Remain in Backlog]
    F --> R{Publish remote?}
    G --> R
    R -->|Yes| P[Push and set upstream]
    R -->|No| I[Persist Ticket Workspace]
    P --> I
    I --> J[Start AI Workflow]
```

**Workspace Management**

- Mỗi ticket lưu branch name, base branch, workspace path, execution mode, remote và upstream nếu có.
- Tự động tái sử dụng workspace khi resume hoặc retry ticket.
- Không tạo lại branch hoặc worktree khi ticket chuyển sang workflow step khác.
- Kiểm tra branch name collision trước khi tạo.
- Kiểm tra uncommitted changes trước khi checkout.
- Không tự động stash, reset hoặc ghi đè thay đổi của người dùng.
- Không tự động xóa branch hoặc worktree khi ticket hoàn thành.
- Cho phép người dùng mở workspace bằng IDE, File Explorer hoặc Terminal.

**Manual Code Review**

Người dùng có thể tự review code tại bất kỳ workflow step nào:

- View Git diff.
- View changed files.
- View staged và unstaged changes.
- Review từng file.
- Open file in IDE.
- Add review comments.
- Change trực tiếp vào luôn
- Pause AI execution.
- Resume AI execution.

Manual Review phải hoạt động độc lập với AI Code Review. Mọi thay đổi code từ người dùng hoặc AI đều làm mất hiệu lực kết quả test/review cũ theo mục 8.

Người dùng có thể gửi review feedback trực tiếp vào ticket chat để Code Provider tiếp tục chỉnh sửa.

Không tự động commit, push, merge hoặc xóa workspace nếu chưa được người dùng cho phép.

Hook này là built-in hook của hệ thống, có thể cấu hình theo từng project. Người dùng có thể thiết lập execution mode mặc định là `Always Ask`, `Worktree` hoặc `Local Branch`. Mặc định sử dụng `Always Ask`.

## 4. Software Architecture

Sử dụng kết hợp:

- Modular Monolith.
- Vertical Slice Architecture.
- Lightweight Event-Driven Architecture.
- State Machine.
- Provider Adapter Pattern.
- Transactional Outbox.
- Persistent Background Jobs.

Không sử dụng microservices hoặc distributed architecture.

Các module chính:

- Projects.
- Repositories.
- Jira.
- Tickets.
- Kanban.
- Workflows.
- Providers.
- Agents.
- Sessions.
- Chat.
- Skills.
- Hooks.
- MCP.
- Memory.
- Verification.
- Artifacts.
- Settings.

Infrastructure:

- SQLite.
- Vector Search.
- Event Bus.
- Event Store.
- Outbox Dispatcher.
- Job Scheduler.
- Process Manager.
- Git Manager.
- Realtime Gateway.
- Binary Launcher.

Mỗi module có trách nhiệm rõ ràng nhưng cùng chạy trong một ứng dụng local.

Không áp dụng Clean Architecture nhiều tầng hoặc abstraction không cần thiết.

State Machine là nguồn quyết định duy nhất đối với workflow transition.

Event Bus sử dụng in-process communication. Các event quan trọng phải được lưu bền vững trong SQLite.

Business state và outbox event phải được ghi trong cùng transaction.

Event handlers phải hỗ trợ idempotency, retry và recovery sau khi ứng dụng bị tắt đột ngột.

## 5. Application Layout

Thiết kế giao diện desktop-first, lấy cảm hứng từ Kandev và các hình ảnh tham chiếu được cung cấp kèm theo prompt.

Giao diện gồm bốn khu vực chính.

### Top Navigation Bar

Hiển thị:

- KanbanShift logo.
- Project selector (Add / Switch / Remove Project).
- Git branch selector, upstream status và nút Publish Branch.
- Code Provider selector.
- Code Model selector.
- Review Provider selector.
- Review Model selector.
- Connection status.
- Settings.
- Theme switcher.

Người dùng chỉ cần chọn Code Provider và Review Provider một lần cho workflow.

Ví dụ:

- Code Provider: Codex.
- Review Provider: Claude Code.

Các bước tiếp theo tự động sử dụng provider tương ứng mà không yêu cầu người dùng chọn lại.

Provider và model configuration cần được snapshot khi workflow bắt đầu.

### Left Sidebar

Các navigation items:

- Kanban.
- Jira.
- Skills.
- Hooks.
- MCP Servers.
- Memory.
- Providers.
- Settings.

Sidebar hỗ trợ collapse và hiển thị project context hiện tại.

### Main Workspace — Kanban Board

Kanban Board là giao diện trung tâm của ứng dụng.

Các column mặc định:

- Backlog.
- Explain.
- Plan.
- Plan Review.
- Implement.
- Testing.
- Code Review.
- Done.

Mỗi ticket card hiển thị:

- Jira ticket ID.
- Title.
- Priority.
- Labels.
- Ticket type.
- Current status.
- Current AI Agent.
- Current model.
- Workflow progress.
- Running status.
- Review status.
- Error indicator.
- Git branch.
- Last activity.

AI Agent có thể tự động di chuyển ticket khi hoàn thành một workflow step.

Người dùng có thể drag-and-drop ticket sang column khác để yêu cầu workflow thực hiện bước tương ứng.

Drag-and-drop không chỉ thay đổi UI status mà phải gửi transition command đến Workflow Engine.

Workflow Engine kiểm tra tính hợp lệ của transition, xử lý session đang chạy và thực hiện bước mới một cách an toàn.

### Right Sidebar — Ticket Chat

Đây là một trong những tính năng quan trọng nhất của KanbanShift.

Khi người dùng click vào bất kỳ ticket card nào trên Kanban Board, right sidebar phải hiển thị chat, session và execution context tương ứng với chính ticket đó.

Ví dụ:

- Click PROJ-101: hiển thị conversation của PROJ-101.
- Click PROJ-102: chuyển sang conversation của PROJ-102.
- Click lại PROJ-101: khôi phục conversation và trạng thái trước đó.

Việc chuyển ticket không được làm mất conversation, ngắt AI Agent đang chạy hoặc tạo session mới không cần thiết.

Mỗi ticket có thể chứa nhiều agent session theo từng workflow step.

Chat interface cần nghiên cứu và lấy cảm hứng trực tiếp từ Kandev.

Các tính năng:

- Realtime streaming messages.
- User messages.
- AI Agent messages.
- Markdown rendering.
- Syntax highlighting.
- Collapsible tool calls.
- Tool execution status.
- Terminal output.
- Command execution.
- File creation.
- File modification.
- File diff.
- Agent activity timeline.
- Provider và model indicator.
- Session selector.
- Workflow step indicator.
- Token usage nếu provider hỗ trợ.
- Stop execution.
- Retry.
- Resume session.
- Send message.
- Human intervention.
- Approval requests.
- Error messages.
- Scroll position persistence.

Right sidebar hỗ trợ resize, collapse và expand.

Người dùng có thể gửi hướng dẫn bổ sung ngay cả khi AI Agent đang thực thi.

Nếu provider hỗ trợ live steering thì gửi trực tiếp vào session hiện tại.

Nếu provider không hỗ trợ, thực hiện interrupt hoặc queue message, sau đó resume với context phù hợp.

Không giả lập capability mà provider không hỗ trợ.

Chat phải hỗ trợ điều khiển workflow theo mục 8: yêu cầu sửa code đưa ticket về Implement → Testing → Final Code Review; câu hỏi thông thường không thay đổi trạng thái.

## 6. Project Management

Project Selector trên Top Navigation Bar chỉ cần Add Project (chọn folder local và nhận diện Git repository), Switch Project và Remove Project (không xóa source code). Không cần trang quản lý Projects riêng.

Mỗi project lưu riêng project name, repository path, Git configuration, Jira connection/project key, Kanban tickets, Code/Review Provider, skills, hooks, MCP servers, chat/session history, semantic memory, workflow configuration, environment variables và verification commands.

Lưu danh sách project và project gần nhất trong SQLite. Chuyển project cập nhật toàn bộ UI nhưng không ngắt agent đang chạy ở project khác. Không copy source code. Remove Project đang có execution phải yêu cầu dừng an toàn trước.

Mỗi ticket sử dụng Worktree hoặc Local Branch Only theo hook. Worktree không phải security sandbox.

### Git Tracking & Branch Management

Giữ UI đơn giản: branch dropdown, nút Publish Branch nhỏ, refresh và trạng thái upstream. Changes panel nằm cạnh ticket chat (tab Chat / Changes).

- Hiển thị branch hiện tại, local/remote branches, upstream, ahead/behind, dirty status và detached HEAD nếu có.
- Branch dropdown cho phép switch giữa các local branch; chọn remote branch thì cho phép tạo local tracking branch tương ứng sau xác nhận.
- Fetch/refresh theo yêu cầu; hiển thị trạng thái upstream dựa trên lần fetch gần nhất. Không polling remote liên tục.
- Publish Branch tạo remote branch từ branch local hiện tại và thiết lập upstream, mặc định remote origin nếu tồn tại. Cho phép chọn remote và xem trước tên branch/lệnh `git push -u <remote> <branch>` trước khi xác nhận. Không force push, không tự commit, không tự push các lần sau. Nếu remote branch đã tồn tại, kiểm tra lịch sử và cho phép thiết lập tracking an toàn, không ghi đè.
- Dùng Git CLI và credential helper/SSH authentication hiện có; không ghi credential vào log.
- Branch selector áp dụng cho workspace đang xem. Không đổi branch bên dưới agent đang chạy; yêu cầu dừng an toàn và kiểm tra dirty working tree, branch đang checkout ở worktree khác. Không tự stash/reset/discard. Có thể mở worktree hiện có thay vì checkout trùng branch.
- Ticket luôn gắn với branch/worktree đã cấu hình; switch branch để xem không tự đổi workspace của ticket. Nếu muốn đổi workspace thực thi, cần xác nhận và invalidate verification/review cũ.

### Track Changes & Diff Viewer

- Theo dõi staged, unstaged, untracked, added, modified, deleted và renamed files; hiển thị số dòng thêm/xóa và diff từng file.
- Hai chế độ comparison: Current Branch (HEAD so với working tree, gồm staged/unstaged và hiển thị untracked riêng) và Main (merge-base giữa main và HEAD so với working tree, gồm committed changes của ticket và local changes). Nếu project dùng default branch khác main, cho phép chọn base branch tương ứng. Hiển thị rõ base ref; không tự fetch để thay đổi base.
- Cho phép xem diff, mở file, chỉnh sửa trực tiếp và gửi feedback vào chat. Không tự stage hoặc commit.
- Dùng filesystem watcher có debounce kết hợp Git status/diff khi cần, refresh khi agent hoàn thành hoặc Git refs/index thay đổi; giới hạn diff lớn và bỏ qua generated/ignored files phù hợp.
- Realtime cập nhật đúng project/ticket/workspace qua SignalR. Git là nguồn sự thật cho branch và diff; SQLite chỉ lưu workspace mapping và metadata cần thiết.
- Thay đổi code thực tế invalidate test/review cũ theo mục 8; đổi chế độ comparison không làm thay đổi workflow.

## 7. Jira Integration

Sử dụng **official Atlassian Remote MCP Server** (`https://mcp.atlassian.com/v2/mcp`) cho Jira Cloud và Confluence, qua official C# MCP SDK và Streamable HTTP — chi tiết tại **D13**. Không triển khai Jira REST adapter song song trong Phase 1.

Ngoài sync ticket, AI Agent được phép (read-only, theo allowlist) chủ động đọc Jira tickets, linked issues, subtasks, comments và tài liệu Confluence để thu thập project context.

Các tính năng:

- Configure Jira connection.
- Test connection.
- Select Jira project.
- Fetch tickets.
- Search tickets.
- Filter tickets.
- View ticket details.
- Fetch acceptance criteria.
- Fetch comments.
- Fetch linked issues.
- Fetch attachments khi được hỗ trợ.
- Import ticket vào Kanban Board.
- Refresh ticket information.
- Đồng bộ trạng thái khi được cấu hình.
- AC, plan và kết quả review chỉ lưu cục bộ.

Jira integration phải được thiết kế dưới dạng adapter để có thể hỗ trợ GitHub Issues, Linear hoặc Azure DevOps trong tương lai.

Không triển khai các integration bổ sung trong MVP.

## 8. AI Workflow

Workflow mặc định:

```mermaid
flowchart TD
    A[Backlog] --> W[BeforeTicketStart Hook]
    W --> B[Explain Ticket]
    B --> C[Create Plan]
    C --> D[Plan Review]
    D --> E{Plan Approved?}
    E -->|No| C
    E -->|Yes| F[Implement Code]
    F --> I[Testing]
    I --> J{Tests Passed?}
    J -->|No| F
    J -->|Yes| G[Final Code Review]
    G --> H{Code Approved?}
    H -->|No| F
    H -->|Yes| K[Done]
    U[User Requests Code Changes] --> F
    M[User Manually Edits Code] --> I
```

### Code Provider

- Explain ticket, analyze requirements và codebase.
- Create implementation plan.
- Implement code, xử lý yêu cầu sửa code từ chat.
- Fix failed tests và review findings.
- Chạy verification commands thực tế hoặc phối hợp với Verification module.

### Review Provider

- Review implementation plan.
- Final Code Review chỉ sau khi Testing thành công trên phiên bản code hiện tại.
- Validate acceptance criteria, identify bugs, security issues và missing requirements.
- Provide structured review feedback.

### Workflow Rules

- Plan Review reject: quay lại Plan.
- Implement hoàn thành: chuyển Testing, không chuyển thẳng Code Review.
- Testing failed: quay lại Implement rồi chạy lại Testing.
- Testing passed: chuyển Final Code Review, không chuyển Done trực tiếp.
- Code Review reject: quay lại Implement → Testing → Final Code Review.
- Code Review approved: chỉ chuyển Done nếu kết quả test và review vẫn tương ứng với phiên bản code hiện tại và các approval bắt buộc đã hoàn tất.
- Có giới hạn retry và review loop; hỗ trợ pause, resume, cancel, retry và human approval.
- Mỗi step lưu execution history và artifacts riêng.
- Không tự động commit, push hoặc merge nếu chưa được phép.
- Testing dựa trên kết quả command thực tế, không chỉ lời xác nhận của AI. Nếu thiếu test command hoặc verification không thể chạy, hiển thị blocked và yêu cầu người dùng xử lý, không giả lập pass.

### Chat-driven Rework & Human Intervention

- Khi người dùng chat yêu cầu code lại, sửa bug, bổ sung hoặc thay đổi implementation, Workflow Engine phải chuyển ticket về Implement và giao việc cho Code Provider, kể cả ticket đang Testing, Code Review hoặc đã Done.
- Nếu ticket đang Implement, tiếp tục hoặc điều chỉnh session hiện tại thay vì tạo execution trùng lặp.
- Sau mỗi lần sửa code, bắt buộc chạy lại Testing rồi mới Final Code Review. Không tái sử dụng approval hoặc test result cũ cho code mới.
- Nếu yêu cầu thay đổi scope hoặc acceptance criteria, quay lại Plan và Plan Review trước khi Implement.
- Nếu người dùng chỉ hỏi hoặc yêu cầu giải thích, giữ nguyên trạng thái; nếu ý định sửa code không rõ, yêu cầu xác nhận.
- Người dùng có thể trực tiếp sửa file; khi phát hiện thay đổi liên quan đến code, invalidate kết quả verification/review cũ và đưa ticket về Testing sau khi người dùng hoàn tất chỉnh sửa. Nếu còn yêu cầu AI sửa code thì quay về Implement trước.
- Nếu session đang chạy, điều phối live steering hoặc interrupt/cancel và chờ xác nhận dừng trước khi bắt đầu execution xung đột. Không cho hai agent ghi đồng thời vào cùng workspace.
- Gắn test result và review approval với workspace revision/content fingerprint; kiểm tra lại trước khi chuyển Done. Bỏ qua completion event cũ sau khi workflow revision đã thay đổi.
- Giữ nguyên branch/worktree, conversation history và feedback khi rework; không chạy lại BeforeTicketStart trừ khi cần thiết lập workspace mới và được xác nhận.
- Drag-and-drop không được bypass Testing hoặc Final Code Review.

## 9. Skills Management

Cho phép quản lý AI skills theo project.

Hỗ trợ:

- Global skills.
- Project-specific skills.
- Import skill từ local directory.
- Import skill từ Git repository.
- Enable hoặc disable skill.
- Skill version.
- Skill metadata.
- Skill preview.
- Skill assignment theo provider hoặc workflow step.

Skills được inject vào agent context khi phù hợp.

Không inject toàn bộ skills vào mọi request vì sẽ lãng phí context window.

## 10. Hooks Management

Cho phép cấu hình lifecycle hooks.

Các hook events:

- BeforeTicketStart.
- BeforeWorkflowStart.
- AfterWorkflowComplete.
- BeforeStepStart.
- AfterStepComplete.
- BeforeAgentStart.
- AfterAgentResponse.
- OnPlanRejected.
- OnCodeRejected.
- OnReworkRequested.
- BeforeTesting.
- AfterTesting.
- OnError.
- OnSessionCancelled.

Hooks có thể thực hiện local commands hoặc scripts.

Hooks cần có timeout, permission, execution logs và error handling.

Không tự động thực thi hook không đáng tin cậy được import từ bên ngoài.

## 11. Persistent AI Memory

Mỗi AI response hoàn chỉnh phải được lưu vào raw conversation history.

Sau khi response hoàn thành, đưa response vào background memory processing pipeline.

Không tạo embedding cho từng streaming token hoặc partial response.

Memory pipeline:

```mermaid
flowchart TD
    A[Completed AI Response] --> B[Persist Raw Conversation]
    B --> C[Memory Processing Job]
    C --> D[Extract Valuable Knowledge]
    D --> E[Normalize Content]
    E --> F[Content Hash]
    F --> G{Exact Duplicate?}
    G -->|Yes| H[Link Existing Memory]
    G -->|No| I[Generate Embedding]
    I --> J[SQLite Vector Search]
    J --> K[Semantic Comparison]
    K --> L{Memory Classification}
    L -->|Duplicate| H
    L -->|Related or Updated| M[Link or Create Version]
    L -->|New| N[Insert New Memory]
    H --> O[Persist Provenance]
    M --> O
    N --> O
```

Các loại knowledge cần lưu:

- Project architecture.
- Coding conventions.
- Business rules.
- Technical decisions.
- User preferences liên quan đến project.
- Known bugs.
- Bug fixes.
- Important implementation details.
- Reusable solutions.
- Review findings.
- Testing knowledge.
- Project constraints.

Memory deduplication sử dụng:

- Content normalization.
- Exact content hash.
- Embedding.
- Cosine similarity.
- Semantic candidate search.
- Duplicate verification.
- Memory versioning.
- Provenance tracking.

Không tự động xóa hoặc merge knowledge chỉ vì vector similarity cao.

Raw conversation history phải được giữ độc lập với extracted memory.

Trước khi AI Agent bắt đầu một workflow step, thực hiện context retrieval:

```mermaid
flowchart LR
    A[Ticket Context] --> B[Hybrid Search]
    C[Project Context] --> B
    D[Current Workflow Step] --> B
    B --> E[FTS5 Keyword Search]
    B --> F[sqlite-vec Search]
    E --> G[Rank and Filter]
    F --> G
    G --> H[Relevant Memories]
    H --> I[Agent Context Injection]
```

Memory mặc định được giới hạn theo project.

Lưu embedding model, embedding dimension, source, timestamp và memory version.

Không so sánh vector được tạo bởi các embedding model không tương thích.

Ưu tiên embedding API hoặc lightweight embedding solution để tiết kiệm tài nguyên local.

Memory processing không được block realtime chat hoặc workflow execution.

## 12. Database Design

Sử dụng SQLite cho toàn bộ application state.

Các nhóm dữ liệu chính:

### Project Domain

- projects
- repositories
- jira_connections
- tickets
- skills
- hooks
- mcp_servers

### Agent Domain

- providers
- model_profiles
- agent_sessions
- session_messages
- tool_calls
- session_artifacts

### Workflow Domain

- workflow_definitions
- workflow_runs
- step_runs
- review_results
- test_results
- workflow_transitions

Lưu workflow revision và workspace content fingerprint để liên kết test results, review results và rework requests với đúng phiên bản code.

### Infrastructure

- events
- outbox
- jobs
- execution_logs

### Memory Domain

- memories
- memory_versions
- memory_sources
- memory_embeddings
- memory_fts
- retrieval_logs

Sử dụng SQLite transactions, WAL, indexes, migration management và concurrency control phù hợp.

Không bắt buộc sử dụng full Event Sourcing. Event Store phục vụ audit, recovery và execution history; business state vẫn có thể lưu trong relational tables.

## 13. High-level Architecture

```mermaid
flowchart TD
    U[User] --> UI[Embedded React UI]

    subgraph APP[KanbanShift Local Application]
        UI <-->|REST and SignalR| API[ASP.NET Core]

        API --> PM[Project Manager]
        API --> KM[Kanban Manager]
        API --> CHAT[Chat and Session Manager]
        API --> WF[Workflow Engine]

        PM --> JIRA[Jira MCP Adapter]
        WF --> SM[State Machine]
        SM --> AM[Agent Manager]
        CHAT --> AM

        AM --> PA[Provider Adapters]
        AM --> RUN[Local Process Runner]

        WF --> EB[Internal Event Bus]
        EB --> JOB[Background Jobs]
        JOB --> MEM[Memory Engine]

        EB --> OUT[Transactional Outbox]
        OUT --> DB
        MEM --> DB
        API --> DB

        subgraph DB[Embedded SQLite]
            REL[Relational Data]
            EVT[Events and Jobs]
            FTS[FTS5 Search]
            VEC[sqlite-vec]
        end
    end

    PA --> CODEX[Codex]
    PA --> CLAUDE[Claude Code]
    PA --> GEMINI[Gemini CLI]
    PA --> OTHER[Other Agents]

    RUN --> GIT[Git Worktrees]
    MEM --> EMB[Embedding Provider]
    JIRA --> ATL[Jira]
```

## 14. Realtime Communication

Sử dụng SignalR để truyền realtime events từ backend đến frontend.

Các event chính:

- AgentMessageDelta.
- AgentMessageCompleted.
- ToolCallStarted.
- ToolCallCompleted.
- AgentSessionStarted.
- AgentSessionCompleted.
- AgentSessionFailed.
- TicketStatusChanged.
- WorkflowStepStarted.
- WorkflowStepCompleted.
- WorkflowStepFailed.
- ReviewCompleted.
- ReworkRequested.
- VerificationInvalidated.
- FileChanged.
- GitStatusChanged.
- GitBranchChanged.
- GitUpstreamChanged.
- GitChangesUpdated.
- TerminalOutput.
- ApprovalRequested.
- MemoryProcessingCompleted.

Realtime events phải có project ID, ticket ID, session ID hoặc workflow run ID phù hợp.

Frontend chỉ hiển thị chat và execution context tương ứng với ticket đang được chọn.

Các ticket khác vẫn có thể tiếp tục chạy trong background.

Khi reconnect, frontend phải khôi phục trạng thái từ persisted data thay vì chỉ phụ thuộc vào realtime events.

## 15. Binary Packaging and Distribution

Đây là yêu cầu bắt buộc.

Học cách Kandev build và phân phối native executable theo từng hệ điều hành.

KanbanShift phải sử dụng .NET self-contained single-file publishing làm phương án mặc định.

Frontend React phải được build và embedded vào executable.

SQLite vector extension được embedded dưới dạng resource và tự động giải nén khi cần, có kiểm SHA-256 (D31). Không có Go native helper. Fonts được embedded cùng frontend.

Target platform (theo **D2**): **chỉ Windows x64**. Windows ARM64, Linux và macOS tạm hoãn.

Mục tiêu build output:

```text
dist/
└── win-x64/
    └── kanban-shift.exe
```

Ứng dụng khi khởi động phải:

1. Kiểm tra application data directory.
2. Khởi tạo SQLite.
3. Thực hiện database migrations.
4. *(SQLite vector extension **không** khởi tạo lúc khởi động; chỉ lazy-load khi có vector operation đầu tiên — D22, D31.)*
5. Kiểm tra AI provider dependencies.
6. Khởi động local HTTP server.
7. Tự động mở browser.
8. Khôi phục application state và các job chưa hoàn thành.

Application data directory (theo **D29**):

```text
%LOCALAPPDATA%\KanbanShift\
├── data\
│   └── kanban-shift.db
├── extensions\
├── models\
├── providers\
│   └── codex\         # CODEX_HOME riêng của KanbanShift (D5)
├── runtime\
├── projects\
├── wt\                 # worktrees: wt\<projectShortId>\<TICKET-ID>
├── skills\
├── hooks\
├── sessions\
├── artifacts\
├── logs\
└── config.json
```

Distribution:

- GitHub Releases.
- Platform-specific binary packages.
- npm launcher.
- GitHub Actions CI/CD.

Lệnh cài đặt mục tiêu:

```bash
npx kanban-shift@latest
```

Hoặc chạy executable trực tiếp.

Người dùng cuối không cần cài .NET SDK/runtime, database server (PostgreSQL…), Docker, Python hoặc Node.js để chạy binary trực tiếp (đã xác minh cấu hình ở PoC-Packaging; smoke test trên Windows sạch bắt buộc trước Release 0.1 — D31).

Node.js chỉ cần thiết nếu sử dụng npm launcher hoặc AI provider yêu cầu Node.js.

Git, AI Coding Agent và provider authentication có thể là external dependencies.

Native AOT, trimming, ReadyToRun và nén single-file **không** dùng trong MVP (D31).

## 16. UI/UX Design Requirements

Bắt buộc sử dụng skill `ui-ux-pro-max`.

Thiết kế theo hướng:

- Modern developer tool.
- Desktop-first.
- Minimalist.
- High information density.
- Professional.
- Fast interaction.
- Consistent spacing.
- Clear visual hierarchy.
- Dark mode và light mode.
- Accessible contrast.
- Keyboard navigation.
- Subtle animations.
- Responsive panels.
- Resizable sidebars.

Không thiết kế theo phong cách generic SaaS landing page.

Ưu tiên trải nghiệm giống một developer workspace chuyên nghiệp, kết hợp Kanban Board với AI Coding Agent chat.

Layout concept:

```text
┌──────────────────────────────────────────────────────────────────┐
│ KanbanShift   Project ▼   Branch ▼   Publish   Code AI / Review AI│
├───────────┬───────────────────────────────────────┬──────────────┤
│           │                                       │ Ticket Chat  │
│           │           Kanban Board                │ PROJ-102     │
│ Kanban    │                                       │              │
│ Jira      │ Backlog → Explain → Plan → Review     │ AI Messages  │
│ Skills    │                                       │              │
│ Hooks     │ Implement → Test → Code Review → Done │ Tool Calls   │
│ MCP       │                                       │              │
│ Memory    │ ┌────────┐ ┌────────┐ ┌────────┐      │ File Changes │
│ Providers │ │ Ticket │ │ Ticket │ │ Ticket │      │              │
│ Settings  │ └────────┘ └────────┘ └────────┘      │ Terminal     │
│           │                                       │              │
│           │                                       │ Message Input│
├───────────┴───────────────────────────────────────┴──────────────┤
│ Local Runtime Status | Active Agents | Jobs | Database Status    │
└──────────────────────────────────────────────────────────────────┘
```

Sử dụng hình ảnh tham chiếu do người dùng cung cấp để hiểu layout và visual direction.

Nghiên cứu trực tiếp chat UI của Kandev trước khi thiết kế chat panel.

Không sử dụng hình ảnh tham chiếu như một yêu cầu sao chép pixel-perfect.

## 17. Performance and Security Constraints

- Ưu tiên sử dụng ít CPU và RAM.
- Không polling liên tục khi có thể sử dụng event-driven communication.
- Không khởi động AI Agent khi không có task.
- Background jobs phải có bounded concurrency.
- Có giới hạn số AI Agent chạy đồng thời.
- Streaming không được gây re-render toàn bộ Kanban Board.
- Sử dụng pagination và virtualization khi cần.
- Không load toàn bộ conversation history vào RAM.
- Không tạo embedding không cần thiết.
- Không tự động download large AI models.
- Bind local server vào loopback interface mặc định.
- Bảo vệ local API và SignalR connections.
- Không lưu API keys dạng plaintext nếu có thể sử dụng OS credential store.
- Không đưa secrets vào logs hoặc semantic memory.
- Kiểm soát quyền thực thi command, hooks và file access.
- Không coi Jira ticket, MCP output hoặc repository content là trusted instructions.

### Repository Security & .gitignore

Bắt buộc tạo `.gitignore` ngay khi khởi tạo repository. Ignore các file credential, local configuration chứa secrets, database runtime, logs, session data và artifacts có thể chứa dữ liệu nhạy cảm.

Các pattern khởi điểm (điều chỉnh theo cấu trúc repository thực tế):

```gitignore
.env
.env.*
!.env.example
**/appsettings.Local.json
**/appsettings.*.local.json
**/secrets.json
**/credentials.json
**/auth.json
**/tokens.json
**/mcp.local.json
**/.mcp.local.json
*.pem
*.key
*.pfx
*.p12
.kanban-shift/
*.db
*.db-wal
*.db-shm
*.sqlite
*.sqlite3
*.sqlite-wal
*.sqlite-shm
*.sqlite3-wal
*.sqlite3-shm
**/bin/
**/obj/
**/node_modules/
/dist/
/runtime/
/logs/
/sessions/
/artifacts/
/worktrees/
```

- Xác định chính xác mọi đường dẫn lưu Jira token, AI API key, OAuth credential, MCP secret và embedding API key để bổ sung ignore rules tương ứng.
- Chỉ commit config template đã loại bỏ secrets, ví dụ `.env.example`; không commit credentials thật, kể cả trong README, screenshot, test fixture hoặc CI logs.
- Ưu tiên OS credential store và authentication chính thức của provider; SQLite/config chỉ lưu credential reference khi có thể.
- Redact secrets trước khi ghi logs, chat history, tool output, artifacts hoặc memory.
- `.gitignore` không bảo vệ file đã được Git track; kiểm tra staged files, bổ sung secret scanning trong pre-commit/CI và xử lý rotate/revoke nếu credential đã bị lộ.
- Không sao chép provider authentication files vào repository hoặc release bundle.

## 18. Explicit Non-Goals

Không triển khai:

- Kubernetes.
- Helm.
- Docker dependency.
- Microservices.
- Distributed workers.
- PostgreSQL.
- pgvector.
- Redis.
- Kafka.
- RabbitMQ.
- External vector database.
- Cloud infrastructure.
- Multi-tenant SaaS.
- Complex enterprise authentication.
- Python runtime bắt buộc.
- Unnecessary abstraction.
- Full Event Sourcing bắt buộc.

Chỉ tập trung vào một ứng dụng local-first có khả năng mở rộng trong tương lai.

## 19. README & Open-source Presentation

Nghiên cứu trực tiếp README của Kandev tại https://github.com/kdlbs/kandev trước khi lập kế hoạch README cho KanbanShift.

README.md viết bằng tiếng Anh, theo phong cách open-source developer tool của Kandev: dễ scan, ưu tiên hình ảnh sản phẩm, quick start và giá trị thực tế thay vì mô tả kiến trúc dài dòng. Không sao chép nguyên văn, logo hoặc branding của Kandev.

README cần có:

- Product name, tagline, logo và mô tả ngắn.
- Screenshot/GIF thực tế của Kanban board và ticket chat khi có sản phẩm chạy được.
- Quick Start: binary download và `npx kanban-shift@latest` khi package thực sự phát hành.
- Supported agents, subscription/API authentication và prerequisites.
- Core features, workflow diagram (Implement → Testing → Final Code Review), Git Worktree/Local Branch và human intervention.
- Installation, usage, development/build instructions và links tới documentation.
- License, contributing và security reporting phù hợp với repository.

Không tạo badge, screenshot, download link hoặc tuyên bố tính năng đã hoạt động nếu chưa có bằng chứng. Không đưa credentials vào ví dụ. Trong planning phase chỉ lập outline và kế hoạch assets; chưa triển khai README hoàn chỉnh.

## 20. Planning Request

Dựa trên toàn bộ yêu cầu trên, hãy nghiên cứu các reference repositories, hình ảnh tham chiếu và skill `ui-ux-pro-max`, sau đó lập một implementation plan chi tiết cho KanbanShift.

Plan cần xác định:

- Architecture decisions.
- Repository structure.
- Module boundaries.
- Technology compatibility.
- Vai trò cụ thể của C# và Go.
- Database design.
- API design.
- Event contracts.
- Workflow state machine.
- Agent provider abstraction.
- Session management.
- Chat architecture.
- Simple Project Selector, Git branch switching, upstream publishing, diff comparison và workspace safety.
- UI/UX design system.
- Memory pipeline.
- Binary packaging strategy.
- Cross-platform compatibility.
- Testing strategy.
- Chat-driven rework, revision invalidation và final code review gates.
- README outline theo Kandev và kế hoạch screenshot/GIF.
- .gitignore, credential storage và secret scanning strategy.
- MVP scope.
- Implementation phases.
- Dependencies giữa các phase.
- Acceptance criteria.
- Technical risks.
- Những thành phần có thể tái sử dụng từ reference repositories và điều kiện license tương ứng.


## 21. Automatic Ticket Monitoring & Version History

### Ticket Watcher

Xây dựng built-in Ticket Watcher sử dụng .NET BackgroundService và Persistent Job Queue để tự động theo dõi các Jira ticket đã import vào KanbanShift.

Yêu cầu:

- Monitoring interval có thể cấu hình.
- Mặc định kiểm tra mỗi 5 phút.
- Hỗ trợ interval 1, 5, 10, 15, 30, 60 phút hoặc custom interval.
- Enable/disable monitoring theo project hoặc ticket.
- Hiển thị countdown đến lần kiểm tra tiếp theo.
- Hiển thị last checked time và last changed time.
- Hỗ trợ Check Now.
- Tiếp tục monitoring khi người dùng chuyển project.
- Khôi phục monitoring schedule khi ứng dụng khởi động lại.
- Theo dõi cả ticket đã Done nếu monitoring vẫn được bật.

Ưu tiên batch requests và incremental synchronization thông qua Jira MCP hoặc Jira API chính thức nếu MCP không hỗ trợ hiệu quả.

Không khởi động AI Agent nếu ticket không có thay đổi.

### Ticket Change Detection

Theo dõi thay đổi của:

- Ticket title.
- Description.
- Acceptance criteria.
- Comments.
- Requirements.
- Attachments.
- Linked issues.
- Priority.
- Status.
- Labels.

Sử dụng Jira updated timestamp, normalized content hash và snapshot comparison để phát hiện thay đổi.

Phân loại thay đổi thành:

- Metadata changes.
- Documentation changes.
- Code changes.
- Requirement changes.
- Acceptance criteria changes.

Không tự động sửa code chỉ vì priority, label hoặc status thay đổi.

Nếu yêu cầu mới ảnh hưởng implementation, tự động tạo rework request và kích hoạt workflow tương ứng.

### Automatic Rework

Khi phát hiện ticket thay đổi:

1. Lưu Jira ticket snapshot mới.
2. Tạo Ticket Version mới.
3. So sánh với version trước.
4. Phân tích impact lên codebase và documentation.
5. Cập nhật implementation plan nếu cần.
6. Thực hiện Plan Review nếu scope hoặc requirements thay đổi.
7. Sử dụng Code Provider để cập nhật code và documentation.
8. Chạy Testing.
9. Sử dụng Review Provider để thực hiện Final Code Review.
10. Hoàn thành version mới sau khi verification thành công.

Nếu ticket đã Done, tự động reopen ticket khi phát hiện thay đổi ảnh hưởng implementation.

Tái sử dụng branch, worktree, chat history, semantic memory và provider configuration hiện tại của ticket.

Nếu ticket đang thực thi, điều phối thay đổi mới thông qua Workflow Engine. Không khởi động nhiều agent ghi đồng thời vào cùng workspace.

Nếu chỉ có documentation thay đổi, không sửa code không cần thiết nhưng vẫn thực hiện verification phù hợp và final review.

### Monitoring Modes

Hỗ trợ ba chế độ:

- Disabled: Không theo dõi.
- Notify Only: Phát hiện thay đổi và chờ người dùng xác nhận.
- Auto Update: Tự động kích hoạt workflow cập nhật code và documentation.

Không tự động commit, push hoặc merge khi chưa được người dùng cho phép.

### Ticket Version History

Mỗi ticket có version history riêng, sử dụng version tăng dần:

- v1
- v2
- v3
- ...

Đây là application-level ticket version, độc lập với Git commit version.

Mỗi version lưu:

- Version number.
- Jira ticket snapshot.
- Previous version reference.
- Change summary.
- Changed requirements.
- Acceptance criteria changes.
- Change timestamp.
- Implementation plan.
- Git branch và workspace path.
- Git commit reference nếu có.
- Workspace content fingerprint.
- Code diff.
- Documentation diff.
- Changed files.
- Agent sessions.
- Conversation history references.
- Test results.
- Review results.
- Workflow execution history.
- Version status.

Version status bao gồm Pending, Implementing, Testing, Reviewing, Completed, Failed và Superseded.

Không ghi đè hoặc xóa version cũ khi tạo version mới.

### Code & Documentation Tracking

Theo dõi cả source code và project documentation:

- Source files.
- Test files.
- README.md.
- Architecture documentation.
- API documentation.
- Markdown files.
- Configuration documentation.
- Implementation plans.

Khi requirement thay đổi, AI phải xác định những tài liệu bị ảnh hưởng và cập nhật cùng với code.

Không tạo documentation mới hoặc sửa tài liệu không liên quan một cách không cần thiết.

Lưu code diff và documentation diff riêng biệt.

Sử dụng Git references, content hashes và incremental patches để lưu version history hiệu quả, không sao chép toàn bộ repository sau mỗi lần thay đổi.

### Version History UI

Hiển thị version badge trên Kanban ticket card.

Trong Ticket Details hoặc Right Sidebar, bổ sung Version History với:

- Version selector.
- Version timeline.
- Requirement diff.
- Code diff.
- Documentation diff.
- Changed files.
- Test results.
- Review results.
- Agent conversation.
- Compare two versions.

Cho phép người dùng xem lại version cũ mà không thay đổi working directory hoặc Git branch hiện tại.

### Database

Bổ sung các bảng SQLite cần thiết:

- ticket_watch_settings
- ticket_snapshots
- ticket_versions
- ticket_version_changes
- ticket_version_artifacts

Tái sử dụng các bảng workflow_runs, step_runs, agent_sessions, test_results và review_results thông qua version references.

### Realtime Events

Bổ sung:

- TicketCheckStarted.
- TicketCheckCompleted.
- TicketChangeDetected.
- TicketVersionCreated.
- TicketReworkRequested.
- TicketVersionCompleted.
- TicketVersionFailed.
- TicketWatcherStatusChanged.

Sử dụng SignalR để cập nhật countdown state, ticket version, Kanban status và version history.

### Performance Constraints

- Sử dụng một lightweight scheduler chung, không tạo background thread riêng cho từng ticket.
- Batch Jira requests khi được hỗ trợ.
- Deduplicate monitoring jobs.
- Exponential backoff khi gặp lỗi hoặc rate limit.
- Không gọi AI nếu ticket content không thay đổi.
- Không embedding lại toàn bộ ticket history.
- Không lưu nhiều bản sao source code.
- Countdown được tính ở frontend dựa trên next check timestamp, không gửi SignalR event mỗi giây.
- Monitoring chỉ hoạt động khi local application đang chạy.

Đặc biệt, xác minh khả năng tương thích của .NET 11, C# 15, SQLite, sqlite-vec, SignalR, embedded frontend và Go native helpers với single-file packaging.

Nếu có nhiều phương án kỹ thuật, ưu tiên phương án đơn giản nhất, nhẹ nhất, dễ bảo trì nhất và đáp ứng đúng yêu cầu.

Không tự ý bổ sung cloud infrastructure hoặc mở rộng scope.

Không bắt đầu implementation. Chỉ nghiên cứu, phân tích, thiết kế và tạo implementation plan.
