# Xác minh chính sách subscription — Anthropic (Claude Code) & OpenAI (Codex)

> Phase 0 · đọc ngày 2026-12-14 · **Không phải tư vấn pháp lý.** Đây là đối chiếu thiết kế KanbanShift với tài liệu công khai của nhà cung cấp tại thời điểm đọc. Chính sách có thể thay đổi; kiểm tra lại trước mỗi release và trước khi phân phối thương mại.
>
> **Kết luận:** Mô hình của D5 **phù hợp với điều khoản hiện tại** của cả hai nhà cung cấp. KanbanShift chạy CLI **nguyên bản do người dùng tự cài**; người dùng đăng nhập qua **luồng chính thức** của nhà cung cấp; KanbanShift **không đọc, lưu, chuyển tiếp hay làm mới credential**. Rủi ro còn lại nằm ở **mức độ tự động hóa**: hạn mức gói subscription được tính cho mức sử dụng cá nhân thông thường. Vì vậy cần mặc định thận trọng và giữ API Key là đường chạy chính thức ngang hàng.

## Nguồn đã đọc

| Nhà cung cấp | Tài liệu |
|---|---|
| Anthropic | [Claude Code — Legal and compliance](https://code.claude.com/docs/en/legal-and-compliance) (mục *Can customers offer Claude Code in their products?*, *Usage policy*, *Authentication and credential use*) |
| Anthropic | [Agent SDK overview](https://code.claude.com/docs/en/agent-sdk/overview) (ghi chú về claude.ai login, branding) |
| OpenAI | [Codex app-server](https://learn.chatgpt.com/docs/app-server) (mục đích tích hợp, `clientInfo`) |
| OpenAI | [Sign in with ChatGPT — Codex app-server](https://developers.openai.com/siwc/token-sharing-open-source/codex-app-server) (chương trình SIWC cho app sở hữu token) |
| OpenAI | [Using Codex with your ChatGPT plan](https://help.openai.com/en/articles/11369540-using-codex-with-your-chatgpt-plan) (hạn mức) |

## Anthropic — Claude Code

**Điều được phép, khớp với KanbanShift:**
- Người dùng tự đăng nhập Claude Code **nguyên bản** bằng subscription của họ. Trang legal nêu rõ điều khoản không ngăn việc này, kể cả khi một nền tảng khác chạy Claude Code.
- Khi một sản phẩm chạy Claude Code: **binary không được sửa đổi**, không được tắt hay hạn chế phương thức xác thực nào. Mỗi người dùng tự xác thực bằng API key, subscription hoặc credential nhà cung cấp cloud của chính họ, và **tự trả phí**.

**Điều bị cấm (KanbanShift không làm):**
- Đưa "Claude.ai login" vào ứng dụng của bên thứ ba.
- Định tuyến request qua credential gói Free/Pro/Max/Ultra **thay mặt người dùng**.
- **Thu thập, lưu trữ hoặc làm trung gian** credential/session token của Claude.ai. Đăng nhập phải hoàn tất qua luồng của Anthropic.
- Trả tiền, bán lại hoặc làm trung gian việc sử dụng Claude cho người dùng cuối.
- Dùng tên/logo "Claude Code" hoặc Anthropic trong tên sản phẩm, logo, hoặc theo cách gợi ý được Anthropic xác nhận. Được phép ghi bằng văn bản thuần rằng sản phẩm "chạy Claude Code".

**Vùng rủi ro:**
- Trang legal ghi rằng hạn mức của gói Pro/Max/Ultra giả định mức sử dụng **thông thường, cá nhân** với Claude Code và Agent SDK. Anthropic có quyền thực thi mà **không báo trước**.
- Một bảng Kanban chạy nhiều agent song song, cộng thêm Auto Update (Phase 2), có thể vượt "ordinary use".

## OpenAI — Codex

**Điều được phép, khớp với KanbanShift:**
- `codex app-server` được OpenAI mô tả là giao diện để **tích hợp sâu Codex vào sản phẩm của bạn**, cũng là giao diện mà extension VS Code dùng. Chỉ transport WebSocket bị đánh dấu experimental; KanbanShift dùng **stdio**.
- Client nên đặt `clientInfo.name` để nhận diện client (OpenAI Compliance Logs). Tích hợp cho doanh nghiệp nên liên hệ OpenAI để vào danh sách known clients.
- Người dùng đăng nhập bằng lệnh chính thức `codex login`. Việc dùng ChatGPT plan được tính vào hạn mức Codex của chính họ.

**Không áp dụng / không làm:**
- Chương trình **Sign in with ChatGPT (SIWC)** dành cho app **tự sở hữu token** OAuth của người dùng và truyền `ACCESS_TOKEN` cho app-server. KanbanShift **không** theo mô hình này vì sẽ phải lưu token, trái D5. Đây chỉ là phương án tương lai nếu muốn có nút đăng nhập ngay trong app, và cần đăng ký theo chương trình đó.
- Không gọi thẳng các endpoint `backend-api` riêng của ChatGPT. Không đọc hay sao chép `auth.json`.

**Vùng rủi ro:** tương tự Anthropic, tự động hóa nặng sẽ tiêu thụ nhanh hạn mức gói; app-server có các phương thức `experimentalApi` có thể thay đổi.

## Hệ quả thiết kế (bổ sung D5)

1. **Giữ nguyên D5:**
   - Chỉ dùng CLI nguyên bản do người dùng tự cài.
   - Đăng nhập, đăng xuất và kiểm tra trạng thái bằng lệnh chính thức, chạy trong terminal hiển thị.
   - Không đụng tới credential.
   - Không tự chuyển sang API billing.
2. **Không có nút "Sign in with Claude/ChatGPT" trong UI KanbanShift.** Nút **Login** chỉ mở terminal chạy `claude auth login` / `codex login` (luồng của nhà cung cấp). Nhãn ghi rõ "mở trình đăng nhập chính thức của <CLI>".
3. **Mặc định thận trọng cho profile Subscription:**
   - Đồng thời tối đa **1 agent session cho mỗi provider subscription** (cấu hình được, có cảnh báo khi tăng).
   - Auto Update (D23) **tắt mặc định** với profile Subscription.
   - Hiển thị quota từ `rate_limit_event` (Claude) và `account/rateLimits/read` (Codex).
   - Gặp lỗi rate limit thì **dừng và hỏi người dùng**, không retry dồn dập.
4. **API Key là đường chạy chính thức ngang hàng**, được khuyến nghị cho việc tự động hóa nặng. Trang provider ghi một dòng giải thích lý do.
5. **Attribution:** Codex `clientInfo = { name: "kanban_shift", title: "KanbanShift", version }`. Claude Code không có trường tương đương.
6. **Branding:** README và UI ghi "uses your locally installed and authenticated Claude Code / Codex CLI". Không dùng tên hay logo Claude Code/Anthropic/OpenAI trong tên sản phẩm, logo hay icon.
7. **Không bundle hay preinstall** Claude Code/Codex trong `kanban-shift.exe` hoặc npm launcher. Người dùng tự cài. Bundle sẽ kéo theo Commercial Terms của Anthropic.
8. **Kiểm tra lại chính sách** là một mục trong checklist mỗi release (link các trang trên).

## Rủi ro (đưa vào plan)
- **R17 — Nhà cung cấp siết chính sách dùng subscription với công cụ điều phối bên thứ ba**, hoặc thực thi giới hạn "ordinary use" không báo trước. Khả năng: Trung bình. Tác động: Cao (luồng Subscription). Giảm thiểu: các mục 3–4 ở trên; API Key ngang hàng; theo dõi trang chính sách mỗi release; nếu bị chặn thì hiện `Blocked(ProviderPolicy)` và hướng dẫn chuyển sang API Key (do người dùng tự quyết, không tự chuyển).
