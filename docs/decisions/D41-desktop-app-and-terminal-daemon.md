# D41. Desktop app, terminal daemon and updates

[Back to the decision index](../decisions.md)

KanbanShift Desktop is three programs in one installer. Each can end without the next one.

| Program | Does | Ends when |
|---|---|---|
| Window (`desktop/`, Electron) | Shows the page of the backend. Nothing else | The user closes it |
| Backend (`backend/`, C#) | Everything of KanbanShift, and the icon next to the clock | The user chooses **Stop KanbanShift** |
| Terminal daemon (`terminal-daemon/`, Node and `node-pty`) | Holds the pseudo terminals of the agent CLIs | It has no terminal left for 60 seconds |

**Closing the window stops no work.** Workflow steps, the MCP proxy and workspace leases live in the backend. **Stop KanbanShift** asks whether terminal agents go on or stop too. **Open in browser** in the same menu shows the same page in a browser.

**The window has no rights.** Sandbox and context isolation are on, it only opens addresses of its own backend, and the page gets a small fixed interface (`desktop/src/contract.ts`): updates, notifications and the ticket to open.

**The daemon** listens on a named pipe or a Unix socket of the user. Both sides prove a token from a private file with HMAC, and the protocol has a number. After a crash or an update of the backend, the new one asks the daemon for its terminals before it marks anything as interrupted, and takes back their leases, ports and MCP grants. "Cannot tell" never counts as "ended". Output stays in memory only (D33). Without the daemon beside it, for example in a development build, the backend runs the terminals itself.

**Sleep.** A terminal agent that is idle for 30 minutes, that nobody looks at and that its CLI can resume is ended and starts again on use. It never sleeps while it waits for an approval or an answer, has a background command, a child process or a queued message, or while the right to write changes hands. An unknown state counts as busy.

**Checkpoints.** Before each writing turn the workspace is saved under a Git ref of its own. The branch, the index and the files stay as they are. A restore saves the current state first. Each ticket keeps 50.

## Distribution

GitHub Releases has the only download: a Windows installer (NSIS), and a DMG and a ZIP for each kind of Mac. electron-builder makes them. The npm launcher, the portable program and the ZIP for Windows ended with 0.13.0. The data folder is the same as before.

The installed app copies its programs to one folder per version and starts them there, so an update never replaces a file in use.

## Updates

electron-updater reads `latest.yml` and `latest-mac.yml` of the newest release and checks the SHA-512 of a download. **Settings → Updates** has three modes: **Check** (default) tells about a new version, **Install** also loads it and installs it when the user quits, **Off** looks only on request.

The desktop status bar has an update shortcut. The Electron process shows a desktop notification for a newly detected version and remembers the last version it announced.

An update never interrupts work:
- **Update & Restart** waits until no workflow step and no chat turn runs, and can be canceled.
- Terminal agents go on in the daemon when both versions speak the same protocol. The number is in `electron-builder.yml` (`vendor.terminalProtocol`) and must equal `PROTOCOL_VERSION`; a test checks it. With another number the update also waits for the open terminals.

macOS replaces an app only when a known developer signed it. Until there is a certificate, a Mac shows the new version with a link.
