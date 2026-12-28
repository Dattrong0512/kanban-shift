# Third-party notices

KanbanShift is licensed under Apache-2.0. It includes or depends on the following third-party components. Exact versions are pinned in `Directory.Packages.props` and the `package-lock.json` files of `frontend`, `desktop` and `terminal-daemon`.

## Bundled in KanbanShift Desktop
| Component | License |
|---|---|
| Electron 45.8.2 with Chromium and Node.js (all notices in `LICENSE.electron.txt` and `LICENSES.chromium.html` of the app) | MIT, BSD-3-Clause and others |
| electron-updater 6.8.11 with builder-util-runtime, debug, fs-extra, js-yaml, jsonfile, lazy-val, lodash.escaperegexp, lodash.isequal, ms, tiny-typed-emitter, universalify | MIT |
| semver | ISC |
| graceful-fs, sax | BlueOak-1.0.0 |
| argparse 2.0.1 | Python-2.0 |
| Node.js 22.23.4 for the terminal daemon (`NODE-LICENSE` beside it) | MIT and others |
| node-pty 1.1.0 (Microsoft), node-addon-api | MIT |
| @xterm/headless 6.0.0, @xterm/addon-serialize 0.14.0 | MIT |

## Bundled in the backend, `kanban-shift.exe`
| Component | License |
|---|---|
| .NET runtime & ASP.NET Core | MIT |
| Microsoft.Data.Sqlite, SQLitePCLRaw (`e_sqlite3`) | MIT / Apache-2.0 |
| SQLite | Public Domain |
| Dapper | Apache-2.0 |
| ModelContextProtocol.Core, ModelContextProtocol, ModelContextProtocol.AspNetCore (official C# MCP SDK) | Apache-2.0 |
| React, React DOM | MIT |
| @microsoft/signalr | MIT |
| @xterm/xterm 6.0.0 | MIT |
| @xterm/addon-fit 0.11.0 | MIT |
| @xterm/addon-webgl 0.19.0 | MIT |
| @xterm/addon-unicode11 0.9.0 | MIT |
| @xterm/addon-search 0.16.0 | MIT |
| @xterm/addon-web-links 0.12.0 | MIT |
| @tanstack/react-virtual 3.15.3, @tanstack/virtual-core | MIT |
| @pierre/diffs 1.7.3, @pierre/theme, @pierre/theming, @pierre/patches, @pierre/highlights | Apache-2.0 |
| shiki, @shikijs/* 4.8.2 (with the grammars of @shikijs/langs), oniguruma-to-es, lru_map, hast-util-to-html | MIT |
| diff 9.0.0 | BSD-3-Clause |
| monaco-editor 0.58.0 (Microsoft), @vscode/diff, marked | MIT |
| dompurify 3.4.17 (used by monaco-editor) | Apache-2.0 (chosen from MPL-2.0 OR Apache-2.0) |
| lucide-react | ISC |
| [lobe-icons](https://github.com/lobehub/lobe-icons) 1.107.0 (LobeHub, the marks of the agents in the app and the README) | MIT |
| @dnd-kit/core, @dnd-kit/accessibility, @dnd-kit/utilities | MIT |
| tslib (dependency of @dnd-kit) | 0BSD |
| react-markdown, remark-gfm and their unified/remark/micromark/mdast/hast dependencies | MIT (some ISC) |
| Tailwind CSS | MIT |
| @fontsource/inter, @fontsource-variable/geist-mono 6.0.0 (font files) | OFL-1.1 ([Geist Mono license](frontend/public/licenses/geist-mono.txt)) |
| Transitive npm deps of @microsoft/signalr (fetch-cookie, tough-cookie, ws, eventsource, …) | Unlicense / BSD-3-Clause / MIT |
| sqlite-vec-windows-x64, sqlite-vec-darwin-arm64, sqlite-vec-darwin-x64 0.1.9 (Alex Garcia, extracted on demand) | MIT OR Apache-2.0 |
| [Model2Vec potion-multilingual-128M](https://huggingface.co/minishlab/potion-multilingual-128M) (MinishLab, separate opt-in download) | MIT |
| [whisper.cpp `ggml-base.bin`](https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base.bin) (converted from [OpenAI Whisper](https://github.com/openai/whisper/blob/main/LICENSE), Copyright (c) 2022 OpenAI; separate opt-in download, 147,951,465 bytes, SHA-256 `60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe`) | MIT |
| Playwright CLI 0.1.27 (`@playwright/cli`, Microsoft) with playwright and playwright-core 1.67.0-alpha-2026-12-17, in the installer with their notices | Apache-2.0 |
| [Z3](https://github.com/Z3Prover/z3) 5.5.0 (Microsoft), in the installer, on Windows with the Visual C++ runtime of its release | MIT |

NuGet and npm production licenses are checked in CI before every release.

## Build & test only (not shipped)
Playwright and playwright-core 1.66.0 (Microsoft, Apache-2.0), used with a separately installed Chromium headless shell for browser tests.
electron-builder 26.18.0 (MIT) makes the installers; esbuild (MIT) and tsx (MIT) build and test the desktop parts.
Vite, TypeScript, ESLint, typescript-eslint, Vitest, jsdom, Testing Library, xUnit v3 — MIT / Apache-2.0 / BSD.
The npm production license check runs in CI (`license-checker-rseidelsohn --onlyAllow …`).
