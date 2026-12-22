# D31. Single-file packaging and pinned native dependencies

[Back to the decision index](../decisions.md)

Release builds produce one self-contained Windows x64 `kanban-shift.exe` (`PublishSingleFile=true`, `SelfContained=true`, `EnableCompressionInSingleFile=false`, `PublishReadyToRun=false`, `PublishTrimmed=false`) with the Vite React bundle and self-hosted fonts embedded as resources, requiring neither .NET nor Node.js at runtime. Native libraries (`e_sqlite3.dll` and embedded `vec0.dll`) are pinned to exact versions and verified by SHA-256 at build time (and on extraction for `vec0.dll`), with clear startup error diagnostics if extraction fails. Distribution uses portable GitHub Releases (`.exe`/`.zip`/`SHA256SUMS.txt`) and the `npx kanban-shift` npm launcher; WinGet packaging and a mandatory clean-machine smoke test were dropped (optional `tools/release/smoke-test.ps1` remains available).
