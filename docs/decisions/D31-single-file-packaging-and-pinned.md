# D31. Single-file packaging and pinned native dependencies

[Back to the decision index](../decisions.md)

Release builds produce one self-contained program per platform, `kanban-shift.exe` for Windows x64 and `kanban-shift` for macOS on Apple silicon and Intel (`PublishSingleFile=true`, `SelfContained=true`, `EnableCompressionInSingleFile=false`, `PublishReadyToRun=true` without a composite image, `PublishTrimmed=false`) with the Vite React bundle and self-hosted fonts embedded as resources, requiring neither .NET nor Node.js at runtime. Native libraries (SQLite and the embedded `sqlite-vec`) are pinned to exact versions and verified by SHA-256 at build time (and on extraction for `sqlite-vec`), with clear startup error diagnostics if extraction fails. Distribution uses portable GitHub Releases (`.exe`/`.zip`, the Mac programs and `SHA256SUMS.txt`) and the `npx kanban-shift` npm launcher; WinGet packaging and a mandatory clean-machine smoke test were dropped (optional `tools/release/smoke-test.ps1` remains available).

**Start time.** Compiling about 220 endpoints at run time took 2.7 s of every start. The Request Delegate Generator and ReadyToRun move that work to the build: 3.3 s became 1.5 s for 22 MB more. A composite image starts in 0.9 s but adds 68 MB, so it is off.

**Tools.** The Playwright CLI and Z3 are not in the release. KanbanShift installs the pinned versions into its `tools` folder after the first start, in the background, when they are missing. Without a network it tries again when a feature needs them.

**macOS.** The programs are signed ad hoc, not notarized: `npx` and `curl` do not mark a download, so macOS starts them. A download by a browser needs one confirmation, see the install guide.
