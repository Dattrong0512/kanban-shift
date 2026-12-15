# PoC-Fingerprint — Git tree hash qua index tạm

> Phase 0 · 2026-12-14 · Git **2.50.1.windows.1** · Windows 11 x64 · repo tổng hợp tạo trong `%LOCALAPPDATA%\Temp` (ngoài OneDrive; Defender real-time bật)
> Harness: [`tools/poc/PoC.Fingerprint`](../../tools/poc/PoC.Fingerprint) (Python, chỉ để đo; production gọi cùng lệnh git từ C#) · Kết quả: [`fingerprint/results.json`](fingerprint/results.json) (độ chính xác + 2k file), [`fingerprint/results-20k.json`](fingerprint/results-20k.json), [`fingerprint/results-fsmonitor-20k.json`](fingerprint/results-fsmonitor-20k.json)
>
> **Trạng thái: HOÀN THÀNH.** Kết luận: **D6 đúng về độ chính xác, nhưng phải đổi bước khởi tạo index tạm.** `read-tree HEAD` tạo index không có stat cache, nên `git add -A` phải hash lại **mọi** file: 7,2s cho 20k file. **Copy index thật làm index tạm** rồi `add -A` cho **cùng tree hash** với chi phí ngang `git status`: 1,6s / 20k file. Kết quả fsmonitor xem F3.

## Cách chạy lại

```powershell
cd tools/poc/PoC.Fingerprint
python -I fingerprint.py "$env:LOCALAPPDATA\Temp\ks-fp" ..\..\..\docs\poc\fingerprint\results.json --sizes 2000
python -I fingerprint.py "$env:LOCALAPPDATA\Temp\ks-fp" ..\..\..\docs\poc\fingerprint\results-20k.json --sizes 20000
python -I fsmonitor_bench.py "$env:LOCALAPPDATA\Temp\ks-fp" ..\..\..\docs\poc\fingerprint\results-fsmonitor-20k.json 20000
```

## Độ chính xác (repo nhỏ, 11 trường hợp + 4 kiểm tra)

| Trường hợp | Fingerprint đổi? | Trả về như cũ → fingerprint cũ? | Index thật không bị chạm |
|---|---|---|---|
| Workspace sạch | = `HEAD^{tree}` ✅ | — | ✅ |
| Sửa file tracked | ✅ đổi | ✅ | ✅ |
| Xóa file tracked | ✅ đổi | ✅ | ✅ |
| Thêm file untracked | ✅ đổi | ✅ | ✅ |
| File bị ignore (`bin/`, `*.log`) | ✅ không đổi | ✅ | ✅ |
| Rename | ✅ đổi | ✅ | ✅ |
| **Rename chỉ đổi hoa/thường** (`Foo.cs` → `foo.cs`) | ⚠️ **không đổi** (`core.ignorecase=true`) | ✅ | ✅ |
| Thư mục rỗng | ✅ không đổi (Git không track thư mục) | ✅ | ✅ |
| CRLF thay LF (`autocrlf=false`) | ✅ đổi | ✅ | ✅ |
| CRLF trong working copy với `autocrlf=true` | ✅ không đổi (đã normalize như khi commit) | — | ✅ |
| Ghi lại cùng nội dung (chỉ đổi mtime) | ✅ không đổi | ✅ | ✅ |
| Có thay đổi staged trong index thật, working tree đã trả về | ✅ không đổi: fingerprint theo **working tree**, không theo staging | ✅ | (kịch bản tự stage) |
| File nhị phân | ✅ đổi | ✅ | ✅ |
| **Worktree** (`git worktree add`) | ✅ sạch = main; đổi trong worktree không ảnh hưởng main. Index tạm nằm ở gitdir của worktree | | |
| **Đồng thời**: 8 fingerprint song song + người dùng chạy `git status`/`git add` | ✅ cả 8 cùng tree, **0 lỗi lock** | | |
| File index tạm còn sót | ✅ không có | | |

## Hiệu năng

| Repo | `read-tree HEAD` → `add -A` (SPEC) | **Copy index thật → `add -A`** | Index tạm giữ lại | `git status` |
|---|---|---|---|---|
| 2 000 file (+2 000 ignored) — sạch | 4 184 ms | **421 ms** | 441 ms | 379 ms |
| 2 000 file — 10 file sửa | 5 546 ms | **344 ms** | 546 ms | — |
| 20 000 file (+2 000 ignored) — sạch | 7 185 ms | **1 613 ms** | 1 634 ms | 1 470 ms |
| 20 000 file — 10 file sửa | 6 838 ms | **1 787 ms** | 1 802 ms | — |

Cả ba cách cho **cùng tree hash** (`strategiesAgreeOnCleanTree = true`).

## Phát hiện chi tiết

### F1 — Khởi tạo index tạm bằng copy index thật
Quy trình mới:
1. Copy `<gitdir>/index` → `<gitdir>/ks-fp-<pid>-<n>.index`. Ghi index là atomic (rename từ `index.lock`), nên copy luôn đọc được bản cũ hoặc bản mới hoàn chỉnh.
2. Chạy `GIT_INDEX_FILE=<tmp> git add -A -- .` rồi `git write-tree`.
3. Xóa file tạm trong `finally`.

Kết quả **luôn phản ánh working tree**: `add -A` ghi đè mọi entry staged bằng nội dung thực trên đĩa. Index thật chỉ được đọc. Giữ một index tạm lâu dài cho mỗi workspace **không nhanh hơn** mà thêm trạng thái cần quản lý, nên không dùng.

**Fallback:** nếu index thật không tồn tại (repo mới chưa có commit) hoặc bị hỏng, dùng `read-tree HEAD`; nếu không có HEAD thì dùng index rỗng.

### F2 — Chi phí ≈ `git status`
Chi phí bị chi phối bởi việc stat toàn bộ working tree, không phải hash. Repo 20k file mất ~1,6s trên máy này (Defender đang bật). Vì vậy:
- Fingerprint chỉ được tính tại các **cổng** đã định ở D6 (đầu/cuối Testing, đầu/cuối Review, trước Done) và sau watcher debounce. Không tính theo từng sự kiện file.
- Mỗi workspace chỉ có **tối đa 1 phép tính đang chạy**. Yêu cầu mới trong lúc đang chạy được gộp lại (coalesce).
- Không chạy trên UI thread; có timeout và hủy được.

### F3 — fsmonitor chỉ giúp một phần
Bật `core.fsmonitor=true` (daemon có sẵn trong Git for Windows) và `core.untrackedCache=true` trên repo 20k file:

| | Không fsmonitor | Có fsmonitor |
|---|---|---|
| `git status` | 1 789 ms | **70 ms** |
| Fingerprint (copy index → `add -A` → `write-tree`) | 1 628 ms | 1 150 ms |
| Fingerprint, 10 file sửa | — | 1 138 ms |

Tree vẫn đúng (`treeStillCorrect = true`). `git status` nhanh hơn 25 lần, nhưng fingerprint chỉ nhanh hơn ~30%: `add -A` trên index tạm vẫn duyệt cây thư mục.

Quyết định:
- **Không tự bật** fsmonitor. Bật nó là sửa config repo của người dùng và chạy thêm một daemon nền.
- Nếu repo **đã bật sẵn** thì KanbanShift tự hưởng lợi (cấu hình được đọc từ repo).
- Tối ưu sau, nếu đo trên repo thật cho thấy cần: dùng `git status --porcelain=v2 -z` (nhanh với fsmonitor) để lấy danh sách path thay đổi, rồi chỉ `git update-index --add --remove` các path đó trên index tạm. Cách này phải được kiểm tra tương đương với `add -A` trước khi dùng.

### F4 — Tác dụng phụ: ghi blob vào `.git/objects`
`git add` ghi blob cho file đã sửa hoặc untracked: 20 file mới tạo ra 22 loose object. Đây là object **không reachable**, `git gc` sẽ dọn sau thời hạn prune mặc định (2 tuần). Rủi ro: file lớn untracked mà không bị ignore (build output, dump) làm `.git` phình to. Biện pháp:
- Trước khi fingerprint, liệt kê untracked file lớn hơn ngưỡng (mặc định 50 MB) bằng `git ls-files --others --exclude-standard`.
- Nếu có, đưa ra **cảnh báo** và gợi ý thêm vào `.gitignore`.
- Không tự sửa `.gitignore`.

### F5 — Giới hạn được chấp nhận
- **Rename chỉ đổi hoa/thường** không được phát hiện trên Windows (`core.ignorecase=true`), giống hệt `git status`. Ghi vào tài liệu; không xử lý riêng.
- Thư mục rỗng không ảnh hưởng (Git không track thư mục).
- Line ending theo cấu hình của repo (`core.autocrlf`, `.gitattributes`), nhất quán với những gì sẽ được commit.
- **Chưa kiểm**: submodule, symlink, Git LFS, sparse checkout. Ghi thành task kiểm thử ở M2.

## Ánh xạ vào quyết định

| Quyết định | Tác động |
|---|---|
| D6 | Giữ định nghĩa (tree hash của working tree, không chạm index thật). **Đổi bước khởi tạo:** copy index thật thay vì `read-tree HEAD` (nhanh hơn 4–10 lần, cùng kết quả). Tối đa 1 phép tính mỗi workspace (coalesce). Cảnh báo file untracked lớn |
| D7 | Phát hiện chỉnh sửa thủ công dựa trên fingerprint: chính xác cho mọi thay đổi nội dung, trừ rename chỉ đổi hoa/thường |
| D17 | Fingerprint chạy được song song với thao tác git của người dùng, không tranh `index.lock` |
