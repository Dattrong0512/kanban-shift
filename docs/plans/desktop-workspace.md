# Plan: Desktop, lasting terminals, chat on the terminal, workspace, Git, PR/CI, review

Work in progress. Delete this file when the work lands; lasting choices go to D41 to D43.
Rules for everybody: `AGENTS.md`, plus `frontend/AGENTS.md` or `backend/AGENTS.md`. English only. Orca (MIT) is an inspiration, never a source of code or text.

## 1. Processes

```
Desktop (Electron, window only) ──HTTP──▶ Backend (C#, tray) ──pipe──▶ Terminal daemon (Node) ──▶ CLIs in PTYs
Browser ─────────────────────────HTTP──▶
```

- Quit Desktop: backend and daemon go on. Tray **Stop KanbanShift** stops the backend and asks **Keep terminal agents** or **Stop all**.
- Backend crash or update: the daemon and its CLIs go on. The backend attaches again.
- No daemon files next to the backend (npm exe): terminals run in the backend as before.

## 2. Daemon protocol, version 1

Folder `terminal-daemon/`: TypeScript, bundled by esbuild into `dist/daemon.cjs`, with the `node-pty` prebuild beside it.
Start: `node daemon.cjs --state <folder>`. The folder is private to the user.

- **Endpoint:** Windows `\\.\pipe\kanbanshift-<16 hex>`, macOS a Unix socket in the state folder with mode 0600.
- **State file** `<state>/daemon.json`, written with a rename after the server listens: `{ "protocol": 1, "version", "pid", "startedAt", "endpoint", "token" }`. `token` is 32 random bytes in hex. It is never logged and never sent.
- **One daemon per state folder.** A second one connects to the recorded endpoint first. When a daemon answers the handshake it exits with code 3. "Cannot tell" is never treated as "dead": exit with code 4 and change nothing.
- **Frames:** `u32 LE length` + `u8 type` + body. `length` counts type and body, at most 8 MiB.
  - type 0: UTF-8 JSON
  - type 1, daemon to client, output: `u8 idLength`, id (ASCII), `u64 LE startOffset`, bytes
  - type 2, client to daemon, input: `u8 idLength`, id, bytes
- **Handshake,** both sides prove the token with HMAC-SHA256 (hex), compared in constant time:
  1. client `{ "hello": { "protocol": 1, "nonce": c } }`
  2. daemon `{ "hello": { "protocol": 1, "version", "nonce": s, "proof": HMAC(token, "daemon:" + c + ":" + s) } }`
  3. client `{ "auth": HMAC(token, "client:" + c + ":" + s) }`, daemon `{ "ready": true }`
  Wrong proof, wrong protocol or 5 s without auth: close. Nothing else is answered before `ready`.
- **Requests** `{ "id": n, "method", "params" }`, answers `{ "id": n, "result" }` or `{ "id": n, "error": { "code", "message" } }`:

| Method | Params | Result |
|---|---|---|
| `start` | `{ sessionId, kind: "pty" \| "process", file, args: string[] \| string, cwd, env, cols, rows, owner?, meta? }` | session |
| `list` | `{}` | `{ sessions: session[] }` |
| `attach` | `{ sessionId, afterOffset? }` | `{ session, startOffset, endOffset, truncated, snapshot? }`, then output frames from `startOffset` |
| `detach` | `{ sessionId }` | `{}` |
| `snapshot` | `{ sessionId }` | `{ data, cols, rows, offset }` |
| `resize` | `{ sessionId, cols, rows }` | `{}` |
| `setMeta` | `{ sessionId, meta }` | `{}` |
| `kill` | `{ sessionId }` | `{}` after the whole process tree is gone |
| `forget` | `{ sessionId }` | `{}`, only for an ended session |
| `shutdown` | `{ force }` | `{}`; without `force` it fails with `busy` while a session lives |

`session` = `{ sessionId, kind, pid, startedAt, cols, rows, endOffset, exitCode: number|null, exited: bool, owner, meta }`.

- `args` as a string is a raw Windows command line without the program name. `env` is the complete environment: the daemon adds nothing.
- `kind: "process"` has no PTY; stdout and stderr are its output, stdin is its input. With `owner` it is killed when the owner session ends.
- `meta` is an opaque string, at most 16 KiB. It is never logged.
- **Events** `{ "event": "exit", "sessionId", "exitCode", "endOffset" }`, sent after the last output frame.
- Each session keeps its last 2 MiB of raw output with byte offsets, and a headless xterm for `snapshot`. `attach` sends `snapshot` only when `afterOffset` is older than the kept bytes. All of it stays in memory (D33).
- A client that reads too slowly pauses the PTY at 4 MiB of unsent data. Without a client, output is kept only in the ring.
- An ended session stays in `list` until `forget`, for one hour at most. The daemon exits after 60 s without a client and without a living session.
- Error codes: `invalid`, `not_found`, `exists`, `start_failed`, `busy`, `too_large`.
- Logs: `<state>/daemon.log`, 1 MiB at most, with ids, methods and error codes only. Never arguments, environment, input or output.

## 3. Backend commands for the Desktop

The Desktop runs the backend program and reads one JSON line from stdout:
- `kanban-shift --desktop --desktop-exe <path>`: starts the backend in the background when needed. `{ "ok": true, "url": "http://127.0.0.1:…/…", "version", "pid" }` or `{ "ok": false, "message", "hint" }`. `url` signs the window in once.
- `kanban-shift --stop --when-idle`: `{ "ok": true, "stopped": true }` or `{ "ok": true, "stopped": false, "busy": ["SHOP-21: Implement"] }`. Terminal agents go on in the daemon.

Packaged layout under `resources/`: `backend/kanban-shift(.exe)`, `terminal-daemon/daemon.cjs`, `terminal-daemon/node(.exe)`. On first start the Desktop copies `backend` and `terminal-daemon` to `<user data>/runtime/<version>/` and starts them there, so an update never replaces a file in use. It removes old versions that no process uses.

The page gets `window.kanbanshiftDesktop` from the preload, and nothing else:
```ts
interface KanbanShiftDesktop {
  platform: 'win32' | 'darwin'
  version: string
  getUpdate(): Promise<DesktopUpdate>
  checkForUpdate(): Promise<DesktopUpdate>
  installUpdate(): Promise<{ installing: boolean; busy: string[] }>
  onUpdate(listener: (update: DesktopUpdate) => void): () => void
  notify(note: { title: string; body: string; ticketId?: string }): void
  onOpenTicket(listener: (ticketId: string) => void): () => void
}
type DesktopUpdate =
  | { state: 'none' | 'checking' | 'unsupported' }
  | { state: 'available' | 'ready'; version: string; url: string }
  | { state: 'downloading'; version: string; percent: number }
  | { state: 'failed'; message: string }
```

## 4. REST for the web app

Errors: `{ error, code }` with 400, 404 or 409. Every path is relative to the workspace and uses `/`. `{checkoutId}` is the id of `GitCheckout`.

**Files** `/api/projects/{projectId}/git/checkouts/{checkoutId}/…`
- `GET files?path=` → `{ entries: [{ name, path, kind: 'file'|'folder'|'link', size, ignored }] }`, one folder, folders first
- `GET files/find?q=&limit=` → `{ paths: string[], truncated }`
- `GET files/content?path=` → `{ path, content: string|null, hash, size, binary, tooLarge, eol: 'lf'|'crlf'|'mixed' }`, content with LF
- `POST files/save` `{ path, content, expectedHash }` → `{ hash }`, or 409 `file_changed` with `currentHash`
- `POST files/create` `{ path, folder }`, `files/rename` `{ path, to }`, `files/delete` `{ paths }` (Recycle Bin or Trash) → 204
- Changes on disk: the existing `GitChanged` event. The page then asks for the hash of its open files: `POST files/hashes` `{ paths }` → `{ hashes: Record<string, string|null> }`

**Bring to Local** `/api/tickets/{ticketId}/local`
- `GET` → `{ target: { path, branch, clean }, ticketBranch, ahead, behind, hasUncommitted, token, options: { checkout: ActionState, merge: ActionState, apply: ActionState }, conflicts: string[] }`
- `POST` `{ mode: 'checkout'|'merge'|'apply', token }` → `{ path, branch }`

**Comments** `/api/tickets/{ticketId}/comments`
- `ReviewComment` = `{ id, path, side: 'old'|'new', line, endLine, snippet, body, source: 'user'|'ai'|'remote', author, state: 'open'|'sent'|'resolved', outdated, currentLine: number|null, createdAt, sentAt, remote?: { threadId, url, canResolve } }`
- `GET` → `{ comments }`; `POST` `{ path, side, line, endLine, body }`; `PATCH /{id}` `{ body?, state? }`; `DELETE /{id}`
- `POST /send` `{ ids?: string[], note? }` → `{ outcome: 'sent'|'queued'|'needsDecision', count }`. Without `ids`: all open ones.

**Checkpoints** `/api/tickets/{ticketId}/checkpoints`
- `GET` → `{ checkpoints: [{ id, createdAt, reason: 'turn'|'takeover'|'restore'|'manual', label, files, additions, deletions }] }`
- `POST` `{ label? }`; `GET /{id}/changes` → `WorkspaceChangesDto`; `POST /{id}/restore` → `{ savedAs }`

**Chat and workflow** `/api/tickets/{ticketId}/writer`
- `GET` → `{ holder: 'none'|'workflow'|'chat', phase: 'idle'|'pausing'|'paused'|'waitingForChat', waitingFor: string|null, request: { id, text, createdAt }|null, queued: [{ id, text, createdAt }] }`, also as the event `writerChanged`
- `POST /request` `{ text }` → `needsDecision` while the workflow writes
- `POST /decide` `{ requestId, choice: 'afterWorkflow'|'takeOver'|'cancel' }`; `POST /cancel-takeover`; `POST /resume`; `POST /cancel-wait`; `DELETE /queue/{id}`

**Pull request** `/api/tickets/{ticketId}/pull-request/…?checkoutId=`
- `POST edit` `{ title?, body?, reviewers?, draft?, state?: 'open'|'closed' }`
- `GET threads` → `{ threads: [{ id, path, line, side, resolved, outdated, url, comments: [{ id, author, body, createdAt }] }] }`; `POST threads/{id}/reply` `{ body }`; `POST threads/{id}/resolve` `{ resolved }`
- `GET checks/{checkId}/log` → `{ name, text, truncated }`, with secrets removed; `POST checks/rerun` → 204
- `GET merge` → `{ head, methods: ('merge'|'squash'|'rebase')[], requirements: [{ key: 'head'|'checks'|'approvals'|'changesRequested'|'conflicts'|'draft'|'threads'|'upToDate'|'mergeQueue'|'local', state: 'met'|'unmet'|'unknown'|'warning', text }], canMerge, url }`
- `POST merge` `{ method, expectedHead }` → `{ merged: true }`, or 409 `head_moved` or `requirements`

**Feed** `/api/projects/{projectId}/agents/…`
- `GET feed?before=&limit=` → `{ items: [{ id, at, ticketId, ticketKey, agent: { kind, name }|null, kind: 'started'|'finished'|'failed'|'paused'|'asleep'|'message'|'files'|'test'|'review'|'git', text }], next }`
- `GET needs-you` → `{ items: [{ id, since, ticketId, ticketKey, kind: 'approval'|'question'|'decision'|'testsFailed'|'conflict'|'ciFailed'|'quota'|'failed', text }] }`, also as the event `needsYouChanged` with `{ count }`

**Upstream** existing `/git/checkouts/{id}/{operation}`: `track-preview`, `track`, `change-upstream`, `stop-tracking`, `push` with `remote`.

## 5. Layout per ticket

`localStorage` key `kanbanshift.workspacePanes.v1`:
```ts
type PaneTab =
  | { id: string; kind: 'chat' | 'plan' | 'changes' | 'test' | 'ticket' | 'terminal' | 'pullRequest' }
  | { id: string; kind: 'file'; path: string; checkoutId: string }
  | { id: string; kind: 'diff'; path: string; checkoutId: string; against: 'head' | 'base' }
type PaneNode =
  | { type: 'group'; id: string; tabs: PaneTab[]; active: string | null }
  | { type: 'split'; id: string; direction: 'row' | 'column'; sizes: number[]; children: PaneNode[] }
```
Default: chat left, the tab of the step right. A closed step tab opens again when the ticket moves on (`syncTicketStep`). Unknown or broken data falls back to the default.

## 6. Who may write

One writer per workspace (D17). Readers run beside it.
- Take over: no new tool starts, the running tool ends, no background command and no `index.lock` are left, the turn stops, a checkpoint is saved, then the lease moves in one transaction. When the checkpoint fails nothing moves and the workflow goes on.
- Nothing times out into a stop. The user can only keep waiting or cancel.
- Text and Enter are typed into a CLI only when it is known to wait for a prompt. A start-up question, an update offer or a trust dialog is never answered by the app.

## 7. Migrations

`0067_review_comments`, `0068_checkpoints`, `0069_workspace_writer`, `0070_terminal_chat`.
