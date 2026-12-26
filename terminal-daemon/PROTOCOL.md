# Protocol of the terminal daemon, version 1

See [D41](../docs/decisions/D41-desktop-app-and-terminal-daemon.md) for the reasons.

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
