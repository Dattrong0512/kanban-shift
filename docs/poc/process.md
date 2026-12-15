# PoC-Process — Job Object, gán job không race, Process Registry, stdio bất đồng bộ

> Phase 0 · 2026-12-14 · .NET runtime **11.0.1** · Windows 11 x64 (10.0.26200)
> Harness: [`tools/poc/PoC.Process`](../../tools/poc/PoC.Process) · Kết quả: [`process/results.json`](process/results.json)
>
> **Trạng thái: HOÀN THÀNH.** Kết luận: **D9 khả thi và đơn giản hơn dự kiến.** .NET 11 có API mới `ProcessStartInfo.StartSuspended` + `SafeProcessHandle.Resume()`, nên quy trình "spawn suspended → gán job → resume" viết được hoàn toàn bằng API managed. Chỉ còn ~6 hàm P/Invoke cho Job Object. Kill app bằng Task Manager không để lại process mồ côi. Process Registry dùng creation time chính xác đến 100 ns, phân biệt được PID bị tái sử dụng.

## Cách chạy lại

```powershell
cd tools/poc/PoC.Process
dotnet build -c Release
.\bin\Release\net11.0\win-x64\poc-process.exe all --out ..\..\..\docs\poc\process
```

Cây process thử nghiệm là "app" → `tree 2 2`, gồm 7 process con/cháu. Tất cả đều là chính exe PoC chạy ở chế độ con, nên **không kill process nào ngoài PoC**.

## Kết quả

| # | Kịch bản | Kết quả | Hệ quả thiết kế |
|---|---|---|---|
| 1 | **App-level job** (`KILL_ON_JOB_CLOSE`, app tự gán mình lúc khởi động) → kill app bằng `TerminateProcess` | ✅ 7/7 process con/cháu chết trong **14 ms** | Bước đầu tiên của startup sequence |
| 2 | **Đối chứng:** không có app job | ❌ **7/7 sống sót** (mồ côi) | Chứng minh app job là bắt buộc |
| 3 | App job + **session job lồng bên trong** | ✅ 7/7 chết trong 7 ms khi kill app | Job lồng nhau hoạt động (Win8+). Launcher (Terminal, Claude Code…) đã đặt app vào một job khác cũng không sao: `orchestratorInAnyJob = true` |
| 4 | `ProcessStartInfo.KillOnParentExit = true` (API mới .NET 11, không có app job) | ✅ Cả cây 7 process chết trong 16 ms | Lớp phòng thủ thứ hai, đặt cho mọi spawn. **Không thay thế** session job vì nó không hỗ trợ Cancel một cây con |
| 5 | Con dùng `StartDetached = true` bên trong app job | ✅ Vẫn bị kill theo app job | Agent CLI không thoát khỏi job bằng detached spawn (job không cho breakaway) |
| 6 | **Race:** con spawn cháu ngay rồi thoát | Start → assign ngay: 30/30 bắt được · Start → chậm 150 ms → assign: **30/30 thoát, assign lỗi** · **`StartSuspended` → assign → `Resume`: 30/30 bắt được** | Race có thật khi luồng bị chậm (GC, thread pool). **Luôn dùng StartSuspended.** Chi phí start ~3 ms, không đổi |
| 7 | Hai session job anh em, Cancel job A | ✅ `TerminateJobObject` kill cây A trong **0.4 ms**; cây B còn 7/7. `QueryInformationJobObject` liệt kê đúng 7 PID | Cancel = protocol interrupt → grace → `TerminateJobObject`. Danh sách PID trong job dùng để ghi registry |
| 8 | Dừng mềm | `Process.Signal(SIGINT/SIGQUIT/SIGTERM)` → **`PlatformNotSupportedException`** trên Windows; `SIGKILL` = kill cứng. **`GenerateConsoleCtrlEvent(CTRL_BREAK)`** với `CreateNewProcessGroup = true` → con nhận `SIGQUIT`, thoát code 131 trong 9 ms | Agent: interrupt theo giao thức (đã có ở PoC-Claude/Codex). Test runner/hook: CTRL_BREAK theo process group → grace → `TerminateJobObject` |
| 9 | **Process Registry** sau crash | ✅ `orphan` (PID + creation time khớp) → kill cả cây · `PID reused` (cùng PID, khác creation time) → **không kill** · `already-exited` → xóa entry. Recovery 43 ms | Khóa là `(pid, creation time FILETIME)`. `Process.StartTime` = FILETIME chính xác đến 100 ns |
| 10 | **Async stdio:** NDJSON 100k dòng (20 MB) + 10k dòng stderr + stdin | ✅ **34 MB/s** (đã gồm parse JSON từng dòng), đúng thứ tự, không deadlock. Dòng đầu tiên sau 130 ms. `InheritedHandles = []` vẫn redirect được | `PipeReader` + đọc stderr song song. Chặn kế thừa handle để agent không nhận handle của app |

## Phát hiện chi tiết

### F1 — Spawn không race bằng API managed (.NET 11)

```csharp
psi.StartSuspended = true;            // CREATE_SUSPENDED
psi.KillOnParentExit = true;          // lớp phòng thủ thứ hai
psi.InheritedHandles = [];            // chỉ std handles được kế thừa
var p = Process.Start(psi)!;
try { sessionJob.Assign(p.SafeHandle); } catch { p.Kill(); throw; }
p.SafeHandle.Resume();
```

Không cần tự viết `CreateProcess` + `STARTUPINFOEX` / `PROC_THREAD_ATTRIBUTE_JOB_LIST`. P/Invoke còn lại: `CreateJobObjectW`, `SetInformationJobObject`, `AssignProcessToJobObject`, `TerminateJobObject`, `QueryInformationJobObject`, `IsProcessInJob`, `GenerateConsoleCtrlEvent`, và `GetProcessTimes` (`Process.StartTime` cũng đủ).

### F2 — Ba lớp chống process mồ côi
1. **App job** gán ngay lúc khởi động: app chết vì bất cứ lý do gì thì OS dọn cả cây.
2. **Session job** cho mỗi agent session, verification run và hook: Cancel = kill đúng một cây.
3. **Process Registry** `(pid, creation_time, kind, owner_id)`: chỉ cần khi hai lớp trên thất bại (ví dụ app bị debugger tách khỏi job). Lúc khởi động, kill khi khớp cả hai giá trị, bỏ qua khi lệch.

`KillOnParentExit` được bật thêm cho mọi spawn. Nó miễn phí và bảo vệ cả khi app job chưa kịp tạo.

### F3 — Dừng mềm trên Windows
`Process.Signal` chỉ hỗ trợ `SIGKILL` trên Windows. Với process hiểu Ctrl+C/Ctrl+Break (`dotnet test`, `npm test`, `pytest`), dùng `CreateNewProcessGroup = true` khi spawn và `GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, pid)` khi Cancel.

**Điều kiện:** app và con phải dùng chung một console. `kanban-shift.exe` là console app nên thỏa mãn. Nếu sau này chạy không có console (ví dụ được npm launcher spawn detached), phải `AllocConsole` ẩn hoặc bỏ qua bước mềm và đi thẳng tới `TerminateJobObject` sau grace. Agent CLI dùng interrupt theo giao thức, không dùng signal.

### F4 — Hiệu năng stdio đủ cho streaming
34 MB/s nhanh hơn nhiều bậc so với tốc độ sinh token của agent. Vẫn giữ delta flush 1s/4KB (D18) để giảm ghi DB, không phải vì giới hạn pipe.

## Ánh xạ vào quyết định

| Quyết định | Tác động |
|---|---|
| D9 | ✅ Xác nhận. App job + session job + registry `(pid, creation time)`; `StartSuspended` + `Resume` (API .NET 11); `KillOnParentExit` bật cho mọi spawn; `InheritedHandles = []` |
| Plan mục 9 | Chốt cách gán an toàn: StartSuspended managed, không cần `CreateProcess` P/Invoke. Graceful cancel cho test/hook = CTRL_BREAK theo process group |
| D10 / D25 | Verification và hook chạy với `CreateNewProcessGroup = true` để dừng mềm được |
| Compatibility matrix | Hàng "Windows Job Object": race đã được giải quyết ✅ |

## Chưa kiểm chứng
- Hành vi khi `kanban-shift.exe` chạy không có console (npm launcher detached): CTRL_BREAK cần `AllocConsole`. Xác minh ở M12.
- Agent CLI thật (node `claude.exe`, `codex.exe`) bên trong session job: PoC-Claude và PoC-Codex đã chạy chúng trong Job Object (`KILL_ON_JOB_CLOSE`), cancel OK, nhưng chưa dùng StartSuspended. Sẽ được phủ bởi contract test ở M4.
