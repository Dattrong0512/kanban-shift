# D31. Single-file packaging and pinned native dependencies

[Back to the decision index](../decisions.md)

The backend is one self-contained program per platform, `kanban-shift.exe` for Windows x64 and `kanban-shift` for macOS on Apple silicon and Intel (`PublishSingleFile=true`, `SelfContained=true`, `EnableCompressionInSingleFile=false`, `PublishReadyToRun=true` without a composite image, `PublishTrimmed=false`) with the Vite React bundle and self-hosted fonts embedded as resources, so it needs no .NET. Native libraries (SQLite and the embedded `sqlite-vec`) are pinned to exact versions and verified by SHA-256 at build time (and on extraction for `sqlite-vec`), with clear startup error diagnostics if extraction fails. Users get it only inside KanbanShift Desktop (D41), together with the terminal daemon, a pinned Node with its license, and Electron. There is no npm launcher, no portable program and no WinGet package. A clean-machine test is optional (`tools/release/smoke-test.ps1`).

**Start time.** Compiling about 220 endpoints at run time took 2.7 s of every start. The Request Delegate Generator and ReadyToRun move that work to the build: 3.3 s became 1.5 s for 22 MB more. A composite image starts in 0.9 s but adds 68 MB, so it is off.

**Tools.** The installer brings Z3 and the Playwright CLI, so nobody installs them and both work without a network and without Node.js on the computer. `desktop/tools` pins both by version and hash, `desktop/scripts/prepare-tools.mjs` collects them, and a test compares the versions with the backend. Together they add 40 MB. A browser is not in the installer, because Windows always has Edge: only a computer without Edge and Chrome downloads the Chromium of the Playwright CLI after the first start. A development build has no installer and downloads all of them into the `tools` folder of its data.

**Signing.** Without a certificate the Windows installer is not signed and SmartScreen asks once. The Mac app is then signed ad hoc and not notarized, and macOS asks to allow it in System Settings. With certificates in the release secrets, electron-builder signs and notarizes both.
