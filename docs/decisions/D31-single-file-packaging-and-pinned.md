# D31. Single-file packaging and pinned native dependencies

[Back to the decision index](../decisions.md)

Release builds produce one self-contained Windows x64 `kanban-shift.exe` (`PublishSingleFile=true`, `SelfContained=true`, `EnableCompressionInSingleFile=false`, `PublishReadyToRun=true` without a composite image, `PublishTrimmed=false`) with the Vite React bundle and self-hosted fonts embedded as resources, requiring neither .NET nor Node.js at runtime. Native libraries (`e_sqlite3.dll` and embedded `vec0.dll`) are pinned to exact versions and verified by SHA-256 at build time (and on extraction for `vec0.dll`), with clear startup error diagnostics if extraction fails. Distribution uses portable GitHub Releases (`.exe`/`.zip`/`SHA256SUMS.txt`) and the `npx kanban-shift` npm launcher; WinGet packaging and a mandatory clean-machine smoke test were dropped (optional `tools/release/smoke-test.ps1` remains available).

**Start time.** Compiling about 220 endpoints at run time took 2.7 s of every start. The Request Delegate Generator and ReadyToRun move that work to the build: 3.3 s became 1.5 s for 22 MB more. A composite image starts in 0.9 s but adds 68 MB, so it is off.

**Tools.** The Playwright CLI and Z3 are not in the release. KanbanShift installs the pinned versions into its `tools` folder after the first start, in the background, when they are missing. Without a network it tries again when a feature needs them.
