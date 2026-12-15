# PoC-Packaging — single-file win-x64 + SPA embedded + SQLite/FTS5 + sqlite-vec + SignalR

> Phase 0 · 2026-12-14 · .NET SDK 11.0.101 / runtime **11.0.1** · Microsoft.Data.Sqlite **11.0.1** (SQLite **3.53.4**, `e_sqlite3`) · sqlite-vec **0.1.9** (gói npm chính thức `sqlite-vec-windows-x64`, MIT OR Apache-2.0) · Vite 8 + React 19 + `@microsoft/signalr` 11 · Windows 11 x64
> Harness: [`tools/poc/PoC.Packaging`](../../tools/poc/PoC.Packaging) · Số liệu: [`packaging/startup.json`](packaging/startup.json), [`packaging/smoke.json`](packaging/smoke.json)
>
> **Trạng thái: HOÀN THÀNH.** Kết luận: **D2 và P-8 khả thi.** Một file `exe` self-contained duy nhất phục vụ được SPA embedded, REST, SignalR (WebSockets), SQLite WAL + FTS5, và nạp được sqlite-vec từ đĩa. Khởi động ~0.43s, RAM idle ~60 MB working set. **Chọn: không nén, không ReadyToRun.** Có **một phát hiện ảnh hưởng thiết kế Memory (D22)**: FTS5 và ICU đều **không gập `đ` → `d`**, nên tìm kiếm tiếng Việt không dấu cần một cột chuẩn hóa riêng.

## Cách chạy lại

```powershell
cd tools/poc/PoC.Packaging
# sqlite-vec (một lần): tải gói npm chính thức, giải nén vào vendor/
cd vendor/sqlite-vec; npm pack sqlite-vec-windows-x64@0.1.9; tar -xzf sqlite-vec-windows-x64-0.1.9.tgz; cd ../..
cd server
dotnet publish -c Release -o ../out/plain                                      # chạy luôn npm ci + vite build
dotnet publish -c Release -o ../out/compress -p:SkipWeb=true -p:Compress=true
dotnet publish -c Release -o ../out/r2r -p:SkipWeb=true -p:R2R=true
cd ..
python scripts/measure.py out ../../../docs/poc/packaging/startup.json 5
python scripts/smoke.py <abs-path>/out/plain/kanban-shift-poc.exe ../../../docs/poc/packaging/smoke.json
```

## Cấu hình publish đã xác minh

```xml
<RuntimeIdentifier>win-x64</RuntimeIdentifier>
<SelfContained>true</SelfContained>
<PublishSingleFile>true</PublishSingleFile>
<IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>
<PublishTrimmed>false</PublishTrimmed>
<InvariantGlobalization>false</InvariantGlobalization>
<DebugType>embedded</DebugType>
<IsTransformWebConfigDisabled>true</IsTransformWebConfigDisabled>   <!-- bỏ web.config của IIS -->
<GenerateEmbeddedFilesManifest>true</GenerateEmbeddedFilesManifest>
<StaticWebAssetsEnabled>false</StaticWebAssetsEnabled>
<!-- wwwroot/** và vec0.dll là EmbeddedResource; target BuildWeb chạy npm ci + npm run build trước BeforeBuild khi publish -->
```

## Kích thước và khởi động

Đo bằng [`scripts/measure.py`](../../tools/poc/PoC.Packaging/scripts/measure.py). Cold = thư mục giải nén native mới và data dir mới (lần chạy đầu trên máy). Warm = trung vị của 5 lần chạy. Thời gian tính từ lúc spawn đến khi `GET /api/info` trả 200 đầu tiên.

| Biến thể | `.exe` | gzip (tải về) | Cold | Warm (trung vị) | Idle 10s: working set / private |
|---|---|---|---|---|---|
| **plain** (chọn) | **107.5 MB** | **46.7 MB** | 0.40 s | **0.43 s** | **59.5 / 21.0 MB** |
| compress | 52.3 MB | — | 0.78 s | 0.56 s | 138.7 / 69.3 MB |
| r2r | 131.7 MB | 54.7 MB | 0.37 s | 0.35 s | 65.1 / 25.7 MB |
| r2r + compress | 60.1 MB | — | 0.67 s | 0.66 s | 135.6 / 99.4 MB |

- **Nén (`EnableCompressionInSingleFile`)** giảm nửa kích thước, nhưng toàn bộ assembly phải giải nén vào RAM: working set tăng **2.3 lần** và khởi động chậm hơn ~30%. Với app chạy nền lâu, đây là lựa chọn sai. Kênh phân phối (npm tarball, GitHub release zip) đã tự gzip, nên tải về chỉ còn ~47 MB.
- **ReadyToRun** nhanh hơn ~80 ms nhưng thêm 24 MB và publish lâu hơn (84s so với 10s). Không đáng ở Phase 1; có thể xem lại khi đo lại trên app thật.
- Sau khi dùng UI thật (SignalR + gọi cả 3 API + sqlite-vec 5k vector): working set 71.9 MB, private 27.4 MB.

## Kết quả chức năng (bản plain)

| # | Hạng mục | Kết quả | Hệ quả thiết kế |
|---|---|---|---|
| 1 | Single-file | ✅ `Assembly.Location` rỗng, `AppContext.BaseDirectory` = thư mục exe. Thư mục publish chỉ có **1 file** | Dùng `AppContext.BaseDirectory` / `Environment.ProcessPath`. Cấm `Assembly.Location` (IL3000) |
| 2 | Native tự giải nén | ✅ Chỉ 2 DLL được giải nén: `e_sqlite3.dll` (1.9 MB) và `aspnetcorev2_inprocess.dll` (0.36 MB, module IIS, không dùng). Mặc định vào `%TEMP%\.net\<app>\<hash>\`, đổi được bằng `DOTNET_BUNDLE_EXTRACT_BASE_DIR` | Chấp nhận mặc định. Runtime tự giải nén lại nếu bị dọn. Ghi vào troubleshooting (AV/TEMP cleanup) |
| 3 | SPA embedded | ✅ `ManifestEmbeddedFileProvider` + `UseDefaultFiles`/`UseStaticFiles`. `index.html` `text/html`, JS 283 KB `text/javascript` | Đúng P-6/M1. Thêm SPA fallback cho route client và cache header cho asset có hash |
| 4 | MSBuild → frontend | ✅ `dotnet publish` tự chạy `npm ci && npm run build` (Vite xuất thẳng vào `server/wwwroot`), publish tổng 10s | Pipeline một lệnh cho CI. `-p:SkipWeb=true` cho các bước publish tiếp theo |
| 5 | SignalR | ✅ Client `@microsoft/signalr` (trình duyệt và Node) kết nối **WebSockets** trong 170–230 ms, `Echo` ~10 ms, tick đúng thứ tự. UTF-8 tiếng Việt + emoji nguyên vẹn | D18 khả thi trên loopback |
| 6 | SQLite | ✅ 3.53.4, `journal_mode=wal`, `ENABLE_FTS5` có sẵn, **không** có `OMIT_LOAD_EXTENSION`. 10k insert trong 1 transaction: **66 ms** | Một writer connection + WAL (đúng kế hoạch) |
| 7 | FTS5 tiếng Việt | ⚠️ `unicode61 remove_diacritics 2` gập `ă/â/ê/ô/ơ/ư` + dấu thanh, nhưng **không gập `đ`** (đây là chữ cái riêng, không phải dấu). `"dang nhap"` **không** khớp "đăng nhập"; `"dong bo"` không khớp "Đồng bộ". Tokenizer `trigram` cũng vậy | Xem F1 |
| 8 | ICU | ✅ Đang dùng `icu.dll` của Windows. ⚠️ `CompareOptions.IgnoreNonSpace` với culture `vi-VN` **không** coi "đăng nhập" = "dang nhap", và cũng không coi "Ăng" = "ang" (collation tiếng Việt coi Ă là chữ cái riêng) | Không dùng culture compare để tìm kiếm; dùng hàm chuẩn hóa riêng (F1) |
| 9 | sqlite-vec — giải nén | ✅ Resource nhúng → `<data>\extensions\sqlite-vec-0.1.9\vec0.dll` qua file tạm + kiểm SHA-256 + `File.Move` (atomic). Lần đầu 9.4 ms; lần sau chỉ kiểm hash 0.9 ms | Đúng kế hoạch (`%LOCALAPPDATA%\KanbanShift\extensions\`) |
| 10 | sqlite-vec — load | ✅ `EnableExtensions(true)` → `LoadExtension(path)` (entry point tự suy ra `sqlite3_vec_init`) → `EnableExtensions(false)`. Load 3.5 ms (lần đầu), 0.6 ms (sau). `vec_version()` = `v0.1.9` | |
| 11 | Chặn `load_extension()` ở SQL | ✅ Sau `EnableExtensions(false)`, `SELECT load_extension(...)` → `not authorized` | Luôn tắt lại ngay sau khi load: SQL (kể cả từ dữ liệu không tin cậy) không thể nạp DLL |
| 12 | Phạm vi extension | ⚠️ Extension là **theo từng connection**: connection khác báo `no such module: vec0` | Load vec0 trong hook mở connection cho cả writer lẫn reader pool (Phase 2) |
| 13 | vec0 hiệu năng | ✅ 5 000 vector × 256 chiều (bằng Model2Vec potion): insert float + int8 300 ms. KNN k=10: **float 6–7 ms**, **int8 2–3 ms**. Top-10 trùng nhau 8/10 (dữ liệu ngẫu nhiên) | Brute-force đủ nhanh cho memory theo project. int8 là mặc định hợp lý (D22). Rerank bằng RRF với FTS5 |
| 14 | Trình duyệt thật | ✅ Mở exe trong browser pane: SignalR "connected (websockets)", tick chạy, `/api/vec` trả kết quả | |

## Phát hiện chi tiết

### F1 — Tìm kiếm tiếng Việt không dấu cần chuẩn hóa riêng
Cả FTS5 lẫn ICU đều không gập `đ/Đ`, nên người dùng gõ "dang nhap" sẽ không tìm thấy memory "đăng nhập". Đề xuất cho D22 (chưa kiểm chứng trong PoC này, nhưng chỉ dùng chính hàm của D29):
- Dùng **một hàm `VietFold` duy nhất**, cũng chính là hàm của branch slug (D29): `đ→d`, `Đ→D` **trước** NFD → bỏ dấu → lowercase.
- Bảng FTS5 lưu **hai cột**: `body` (nguyên bản, để hiển thị và snippet) và `body_folded` (qua `VietFold`, tokenizer `unicode61`). Truy vấn cũng qua `VietFold` rồi tìm trên `body_folded`.
- Test tiếng Việt bắt buộc trong bộ test của Memory: "dang nhap" ↔ "đăng nhập", "dong bo" ↔ "Đồng bộ".

### F2 — Không nén, không ReadyToRun
Đã nêu ở bảng kích thước. Kích thước tải về do gzip của kênh phân phối quyết định (~47 MB), không phụ thuộc nén single-file.

### F3 — Thư mục giải nén native
`e_sqlite3.dll` được giải nén vào `%TEMP%\.net\kanban-shift\<hash>\` ở lần chạy đầu; chênh lệch cold/warm nằm trong sai số đo. Rủi ro: công cụ dọn TEMP hoặc AV chặn DLL trong TEMP. Runtime tự giải nén lại khi thiếu. Nếu gặp AV trong thực tế, phương án B là tắt `IncludeNativeLibrariesForSelfExtract` và tự giải nén `e_sqlite3.dll` vào `%LOCALAPPDATA%\KanbanShift\native\` như vec0 (dùng `NativeLibrary.SetDllImportResolver`). Chưa cần ở Phase 1.

### F4 — Phân phối sqlite-vec
Gói npm `sqlite-vec-windows-x64` (tác giả asg017) chứa `vec0.dll` 289 KB, license **MIT OR Apache-2.0**, tương thích Apache-2.0 (D19). Build: tải đúng phiên bản pin, kiểm SHA-256 (`fcf98662…a6476e6`) trước khi nhúng. **Không commit binary** vào repo; ghi vào `THIRD-PARTY-NOTICES`.

## Chưa kiểm chứng
- Chạy trên **máy sạch** (không có .NET SDK/Node). Self-contained không phụ thuộc runtime cài sẵn, nhưng nên thử bằng Windows Sandbox hoặc VM trước M12.
- **SmartScreen / Mark-of-the-Web** với exe chưa ký khi tải từ GitHub hoặc npm. Cần cân nhắc code signing trước bản 1.0.
- Single-instance (mutex/pipe) và bootstrap token: thuộc PoC-Process và M1.

## Ánh xạ vào quyết định

| Quyết định | Tác động |
|---|---|
| D2 / P-8 | ✅ Xác nhận: self-contained single-file, `IncludeNativeLibrariesForSelfExtract`, không trim/AOT. **Không nén, không R2R** |
| Kế hoạch mục 2 (compatibility) | .NET 11.0.1, ASP.NET single-file + embedded SPA, SignalR, Microsoft.Data.Sqlite + FTS5, sqlite-vec load: tất cả ✅ |
| D18 | SignalR WebSockets trên loopback ✅ |
| D22 Memory | sqlite-vec int8 khả thi (KNN ~2–3 ms / 5k vector). Extension load theo connection, tắt lại `EnableExtensions`. **Cột FTS5 đã `VietFold`** (F1) |
| R5 | Hạ xuống thấp: load và giải nén đã chạy. Còn rủi ro AV/TEMP (F3) |
