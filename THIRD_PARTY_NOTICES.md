# Third-party notices

KanbanShift is licensed under Apache-2.0. It includes or depends on the following third-party components. Exact versions are pinned in `Directory.Packages.props` and `frontend/package-lock.json`.

## Bundled in `kanban-shift.exe`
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
| lucide-react | ISC |
| [lobe-icons](https://github.com/lobehub/lobe-icons) 1.107.0 (LobeHub, the marks of the agents in the app and the README) | MIT |
| @dnd-kit/core, @dnd-kit/accessibility, @dnd-kit/utilities | MIT |
| tslib (dependency of @dnd-kit) | 0BSD |
| react-markdown, remark-gfm and their unified/remark/micromark/mdast/hast dependencies | MIT (some ISC) |
| Tailwind CSS | MIT |
| @fontsource/inter, @fontsource/jetbrains-mono (font files) | OFL-1.1 |
| Transitive npm deps of @microsoft/signalr (fetch-cookie, tough-cookie, ws, eventsource, …) | Unlicense / BSD-3-Clause / MIT |
| sqlite-vec-windows-x64, sqlite-vec-darwin-arm64, sqlite-vec-darwin-x64 0.1.9 (Alex Garcia, extracted on demand) | MIT OR Apache-2.0 |
| [Model2Vec potion-multilingual-128M](https://huggingface.co/minishlab/potion-multilingual-128M) (MinishLab, separate opt-in download) | MIT |
| Playwright CLI 0.1.27 (`@playwright/cli`, Microsoft, downloaded from npm after the first start) | Apache-2.0 |
| [Z3](https://github.com/Z3Prover/z3) 5.5.0 (Microsoft, downloaded after the first start) | MIT |

Exact pinned versions live in `Directory.Packages.props` and `frontend/package-lock.json`; NuGet and npm production licenses are verified in CI before every release.

## Build & test only (not shipped)
Playwright and playwright-core 1.66.0 (Microsoft, Apache-2.0), used with a separately installed Chromium headless shell for browser tests.
Vite, TypeScript, ESLint, typescript-eslint, Vitest, jsdom, Testing Library, xUnit v3 — MIT / Apache-2.0 / BSD.
The npm production license check runs in CI (`license-checker-rseidelsohn --onlyAllow …`).
