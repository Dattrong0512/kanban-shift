# PoC-AtlassianMCP — Atlassian Remote MCP qua C# MCP SDK

> Phase 0 · 2026-12-14 · Endpoint `https://mcp.atlassian.com/v2/mcp` (Streamable HTTP) · `ModelContextProtocol.Core` **2.4.1** (Apache-2.0) · server `atlassian-mcp-server 1.0.0`, protocol **`2026-07-28`** · .NET SDK 11.0.101 · Windows 11 x64
> Harness: [`tools/poc/PoC.AtlassianMcp`](../../tools/poc/PoC.AtlassianMcp) · Kết quả (chỉ số, không có nội dung tenant): [`atlassian-mcp/results.json`](atlassian-mcp/results.json) · Danh sách tool + input schema: [`atlassian-mcp/tools.json`](atlassian-mcp/tools.json)
>
> **Trạng thái: HOÀN THÀNH.** Kết luận: **D13 (MCP-first, không REST adapter ở Phase 1) khả thi.** OAuth 2.1 + DCR + PKCE chạy được bằng SDK chính thức, không cần đăng ký app thủ công. Phân trang, batch JQL, comments, Confluence và changelog đều hoạt động. Có **3 điểm bắt buộc phải xử lý trong thiết kế**: (1) `executeWrite`/`executeDestructive` vẫn xuất hiện trong `tools/list` dù chỉ xin read scope; (2) `updated` của issue chỉ chính xác **đến phút**; (3) Acceptance Criteria không có field chuẩn, mà được ánh xạ theo **tên hiển thị** custom field.

## Cách chạy lại

```powershell
cd tools/poc/PoC.AtlassianMcp
dotnet run -c Release -- login                      # mở trình duyệt, người dùng tự đăng nhập; token lưu DPAPI
dotnet run -c Release -- tools --out ../../../docs/poc/atlassian-mcp
dotnet run -c Release -- call getAccessibleAtlassianResources '{}' --out $env:TEMP\ks-atl
dotnet run -c Release -- logout                     # xóa token cache
```

Token cache PoC: `%LOCALAPPDATA%\KanbanShift-poc\atlassian-token.bin` (DPAPI CurrentUser). Output thô của `call` (có nội dung ticket thật) được ghi vào `%TEMP%`, **không đưa vào repo**.

## Tóm tắt kết quả

| # | Kịch bản | Kết quả | Hệ quả thiết kế |
|---|---|---|---|
| 1 | Discovery khi chưa xác thực | ✅ POST không token → `401` + `WWW-Authenticate: resource_metadata=".../.well-known/oauth-protected-resource/v2/mcp"` → AS `auth.atlassian.com` (authorize, `/oauth/token`, DCR, PKCE S256, `token_endpoint_auth_method=none`, có CIMD) | SDK tự đi hết chuỗi RFC 9728 → RFC 8414 |
| 2 | Đăng nhập OAuth (DCR + PKCE, loopback `127.0.0.1:<port>`) | ✅ **55.7s**, phần lớn là thời gian người dùng thao tác | Nút **Connect Jira** mở trình duyệt hệ thống. KanbanShift không bao giờ thấy mật khẩu |
| 3 | Kết nối lại bằng token cache | ✅ 528–625 ms, không mở trình duyệt | `ITokenCache` → Credential Manager/DPAPI (D5) |
| 4 | `tools/list` | ✅ 19 tool, 101 ms. 17 tool `readOnlyHint=true`; **`executeWrite`** (ro=false) và **`executeDestructive`** (destructive=true) **vẫn được liệt kê** dù chỉ xin read scope | **Allowlist ở Proxy là bắt buộc** — không được dựa vào scope hay hint |
| 5 | `getAccessibleAtlassianResources` | ✅ 151 ms. cloudId + URL site, 14 product, tất cả `access: read-only` | Lưu cloudId cho project; chọn site khi có nhiều site |
| 6 | `discover` (catalog operation) | ✅ ~115 ms. **`searchableCount 127 / totalCatalogSize 454`**. Truy vấn "create/transition/comment/delete issue" chỉ trả về operation `executeRead` | Server lọc catalog theo scope → read scope thực sự chặn ghi ở tầng discover. Lớp chặn thứ hai vẫn là Proxy |
| 7 | `searchJiraIssuesUsingJql` + phân trang | ✅ 0.8–1.1s. `nextPageToken` (180 ký tự) + `isLast`; trang 2 OK | Import và Watcher dùng token, không dùng `startAt` |
| 8 | Batch JQL cho Watcher | ✅ `key in (A, B) AND updated >= 'yyyy/MM/dd HH:mm'` — 1 request cho nhiều ticket, 1.09s | D23: watcher gom ticket theo lô, 1 call/chu kỳ/site |
| 9 | `getJiraIssue` — 3 view | ✅ `compact` 7 field / ~1 KB · `evidence` 13 field / ~7 KB, có `customFields` ánh xạ **tên → {id, value}** (29 field) và `comment.total` · `full` 19 field / **~88 KB** | Import dùng `evidence`; tránh `full` (tốn token và băng thông) |
| 10 | `fields` + `fieldsByKeys` | ✅ Lấy đúng tập field. Field rỗng (issuelinks, subtasks) **bị bỏ khỏi output**, không trả mảng rỗng | Parser coi field vắng mặt = rỗng |
| 11 | `listJiraIssueComments` | ✅ 552 ms. `startAt/maxResults/total/isLast`; `getJiraIssue` chỉ nhúng ≤20 comment | Dùng tool riêng cho comment |
| 12 | `searchConfluence` (CQL) | ✅ 1.1s. `cursor` + `_links.next`, có `lastModified` | Tài liệu liên kết của ticket (D13) |
| 13 | `executeRead` → `listJiraIssueChangelogs` | ✅ 466 ms. Timestamp `created` chính xác **đến mili giây** | Nguồn chính xác cho phát hiện thay đổi (xem F2) |
| 14 | Lỗi | ✅ Key không tồn tại → `isError=true`, `{error, message, statusCode: 404}`. Operation không tồn tại → `statusCode: 400` + gợi ý dùng discover | Map `statusCode` → `JiraError` có kiểu |
| 15 | Rate limit | ✅ Header `X-Ratelimit-Limit: 100`, `-Remaining`, `-Reset` (epoch giây), `-Nearlimit` (ở auth). Reset lăn trong ≤60s. ~25 lượt chạy không gặp `429` | Token bucket phía client + đọc `Remaining`/`Retry-After` |

Không gọi: `executeWrite`, `executeDestructive` (cấm trong PoC), `search` (Rovo, mỗi lần tốn tới 10 Rovo Credits).

## Phát hiện chi tiết

### F1 — Tool ghi/xóa lộ ra dù chỉ có read scope
`tools/list` luôn trả `executeWrite` và `executeDestructive`. Dù chỉ có read scope, `discover` không trả operation ghi nào (catalog bị lọc còn 127/454), nên khả năng cao server sẽ từ chối các lệnh ghi. Tuy vậy, PoC **cố ý không thử** gọi ghi. Thiết kế:
- MCP Proxy (`/mcp/agent`) dùng **allowlist theo tên tool _và_ tên operation**. Agent chỉ thấy `getJiraIssue`, `searchJiraIssuesUsingJql`, `listJiraIssueComments`, `searchConfluence`, `getConfluenceContent`, `getAccessibleAtlassianResources`, cùng `executeRead` giới hạn trong một danh sách operation cố định (ví dụ `listJiraIssueChangelogs`).
- `discover` **không** được expose cho agent, vì nó mở ra 127+ operation.
- `executeWrite` chỉ được gọi bởi **backend KanbanShift** (không qua agent), sau khi người dùng xác nhận. Việc này cần thêm write scope theo chế độ "incremental consent" khi người dùng bật Jira write lần đầu. `executeDestructive` **không bao giờ** được expose.
- Không tin `readOnlyHint`: đó là gợi ý từ server, không phải cơ chế bảo mật.

### F2 — `updated` chỉ chính xác đến phút
Cả `getJiraIssue` lẫn JQL trả `updated` dạng `yyyy-MM-ddTHH:mm±zzzz` (không có giây). Trong khi đó, JQL `updated >= 'yyyy/MM/dd HH:mm'` cũng chỉ lọc được theo phút. Watcher (D23):
- Dùng watermark `updated >= (lastSeen − 1 phút)` rồi **khử trùng lặp** bằng hash nội dung các field đã import (summary, description, AC, status, labels, priority, comment.total). Không so sánh timestamp bằng `>`.
- Khi cần biết chính xác cái gì đổi, đọc `listJiraIssueChangelogs` (timestamp có mili giây) qua `executeRead`.
- `ticket version` (D26) tăng khi hash nội dung đổi, không phải khi `updated` đổi.

### F3 — Acceptance Criteria không có field chuẩn
Trên site thử nghiệm không có field "Acceptance Criteria". View `evidence` trả `customFields` ánh xạ **tên hiển thị → `{id, value}`**. Thiết kế (D29):
- Mỗi project có cài đặt **AC source**: một custom field (chọn theo tên từ danh sách `customFields`, lưu bằng `id`), hoặc một mục trong description (heading "Acceptance Criteria"), hoặc "không có".
- Nếu không tìm thấy AC → bước Explain đề xuất AC và người dùng xác nhận (đúng như D29).

### F4 — Kích thước response và chi phí token
`full` lớn hơn `evidence` khoảng 12 lần (~88 KB so với ~7 KB) cho cùng một issue. Description trả về dạng **markdown** (mặc định `responseContentFormat`), phù hợp để đưa thẳng vào prompt. Import dùng `evidence` + `fields` tường minh. Proxy cho agent nên **ép view `compact`/`evidence`** và cắt output vượt ngưỡng.

### F5 — Rate limit và mô hình kết nối
- 100 request / cửa sổ ≤60s mỗi token. Mỗi lần mở session tốn thêm 1 request `initialize`.
- Backend giữ **1 `McpClient` dùng lâu dài cho mỗi site** (không connect lại cho từng call). Watcher, import và Proxy dùng chung một token bucket. Khi `Remaining < 10` hoặc gặp `429`/`Retry-After` thì hoãn watcher trước, ưu tiên thao tác do người dùng kích hoạt.

### F6 — OAuth trong ứng dụng thật
- DCR cho phép KanbanShift **không cần client_id đăng ký sẵn**. Mỗi máy tự đăng ký client (`client_name = "KanbanShift"`). Cần lưu kết quả DCR (client_id) cùng token trong Credential Manager để tránh đăng ký lại mỗi lần.
- Redirect loopback `http://127.0.0.1:<port ngẫu nhiên>/oauth/callback` chạy được. Trang callback phải đóng listener ngay sau khi nhận `code` và kiểm tra `state`/`iss`.
- Scope chi tiết theo product (`read:jira:agent-interface`, `search:jira:agent-interface`, …). Phase 1 xin bộ read tối thiểu như PoC. Write scope xin bổ sung khi bật Jira write.
- **Làm mới token & lỗi xác thực (đã hoàn thiện ở `feature/jira-mcp-hardening`):**
  - `ModelContextProtocol.Core` (`ClientOAuthProvider`) thực hiện refresh tự động qua `refresh_token` (khi token hết hạn cục bộ hoặc gặp HTTP `401` kèm `WWW-Authenticate`), lưu bộ token mới (kèm DCR `client_id`) vào Windows Credential Manager qua `CredentialTokenCache` (đăng ký mọi token vào `SecretRedactor`), rồi thử lại request lỗi **đúng 1 lần**.
  - Callback tương tác của `JiraGateway.ConnectAsync` được giới hạn trong thời gian sign-in ban đầu để lỗi refresh về sau không bao giờ mở lại trình duyệt hay đụng `LoopbackAuthorization` đã đóng.
  - Khi refresh thất bại (`400 invalid_grant`, `401`, thu hồi token) hoặc API token (Basic) hết hiệu lực (`401`/`403`): trạng thái kết nối chuyển sang `ReconnectRequired` (lưu bền vững, phát `JiraConnectionChanged`, hiện icon + chữ **"Reconnect required"** trong UI và Watcher), các lệnh tiếp theo fail-fast (không lặp vô hạn, không log token) cho tới khi người dùng kết nối lại hoặc bấm **Test connection**. Lỗi tạm thời `429`/`5xx` ở token endpoint không đánh dấu `ReconnectRequired`.
  - Đã kiểm chứng tự động bằng `JiraAuthHardeningTest` trên `FakeAtlassianMcp` (import, refresh, Ticket Watcher, cold start, refresh failure, Basic 401/403).

### F7 — Prompt injection
Nội dung description/comment là văn bản do người dùng Jira viết và được trả nguyên trạng (markdown). Điều này khớp với ràng buộc "Không coi Jira ticket, MCP output … là trusted instructions": khi đưa vào prompt, phải bọc trong khối dữ liệu có nhãn và không cho phép nó kích hoạt tool ghi.

## Ánh xạ vào quyết định

| Quyết định | Tác động |
|---|---|
| D13 MCP-first | ✅ Xác nhận. Không cần REST adapter cho Phase 1 |
| D14 MCP Proxy | Allowlist theo tool **và** operation (`executeRead`). Ẩn `discover`, `executeWrite`, `executeDestructive`, `search`. Ép view và giới hạn kích thước output |
| D23 Watcher | Batch JQL theo lô `key in (...)`, watermark lùi 1 phút + hash nội dung. Changelog khi cần chi tiết. Token bucket dùng chung |
| D26 Version | `ticket version` theo hash nội dung đã import, không theo `updated` |
| D29 AC | Cài đặt AC source theo project (custom field id / heading trong description / none) |
| D5 Credentials | Token + DCR client lưu Credential Manager. Đăng xuất = xóa cả hai |

## Rủi ro mới

- **R15 — Bề mặt tool Atlassian thay đổi phía server.** Danh sách tool và catalog operation do Atlassian kiểm soát (protocol `2026-07-28`, tool đang có nhãn "Beta"). Giảm thiểu: contract test `AtlassianContractTest` so sánh allowlist của Proxy (`AgentToolPolicy`) và `JiraGateway` với snapshot `tools.json` (offline trong CI) và so `tools/list` + input schema thực tế khi bật `KANBANSHIFT_LIVE_JIRA=1` (opt-in ngoài CI). Tool mới hoặc chưa duyệt **mặc định bị chặn** ở cả Proxy lẫn Gateway; `executeWrite` và `executeDestructive` không bao giờ lộ ra.

## Làm mới snapshot `tools.json` an toàn (R15)

Chỉ lưu **tên tool, annotation (`readOnlyHint`/`destructiveHint`) và `inputSchema`** vào `docs/poc/atlassian-mcp/tools.json`. **Tuyệt đối không** đưa dữ liệu tenant (URL site, `cloudId`, key/nội dung issue, email, token, `Mcp-Session-Id`) vào repo.

1. **Kiểm tra drift bằng live contract test (opt-in, luôn skip trong CI):**
   ```powershell
   # Cách 1: dùng phiên OAuth đã đăng nhập sẵn trong KanbanShift (Windows Credential Manager)
   $env:KANBANSHIFT_LIVE_JIRA = "1"
   dotnet test --solution kanban-shift.slnx -c Release -- --filter-class "KanbanShift.Tests.AtlassianContractTest"

   # Cách 2: dùng API token của một Jira Cloud demo site (không dùng dữ liệu thật)
   $env:KANBANSHIFT_LIVE_JIRA = "1"
   $env:KANBANSHIFT_LIVE_JIRA_EMAIL = "demo@example.com"
   $env:KANBANSHIFT_LIVE_JIRA_API_TOKEN = "<api-token>"
   dotnet test --solution kanban-shift.slnx -c Release -- --filter-class "KanbanShift.Tests.AtlassianContractTest"
   ```
   Nếu có thay đổi về danh sách tool, cờ `readOnlyHint`/`destructiveHint` hoặc `inputSchema` của các tool KanbanShift đang dùng, test sẽ in diff rõ ràng theo đường dẫn trường.

2. **Cập nhật snapshot `tools.json` khi thay đổi là hợp lệ:**
   ```powershell
   Push-Location tools/poc/PoC.AtlassianMcp
   dotnet run -c Release -- login                              # đăng nhập tài khoản demo, token lưu DPAPI ngoài repo
   dotnet run -c Release -- tools --out ../../../docs/poc/atlassian-mcp
   dotnet run -c Release -- logout                             # xóa token cache PoC ngay sau khi xong
   Pop-Location
   ```
   Chỉ chạy lệnh `tools` (chỉ gọi `tools/list`), **không** chạy `call` vào thư mục `docs/`.

3. **Kiểm tra vệ sinh dữ liệu & contract trước khi commit:**
   - Rà `git diff docs/poc/atlassian-mcp/tools.json`: xác nhận chỉ có metadata tool (`name`, `title`, `description`, `readOnlyHint`, `destructiveHint`, `inputSchema`, `server`, `protocol`, `scopes_requested`, `rate_limit_headers_seen`) và **không có** site URL, `cloudId`, email, issue key, token hay `Mcp-Session-Id`.
   - Nếu tool mới xuất hiện, nó mặc định vẫn bị chặn — chỉ thêm vào `AgentToolPolicy` / `JiraGateway.AllowedTools` sau khi rà soát read-only.
   - Chạy lại offline contract test:
     ```powershell
     dotnet test --solution kanban-shift.slnx -c Release -- --filter-class "KanbanShift.Tests.AtlassianContractTest"
     ```
