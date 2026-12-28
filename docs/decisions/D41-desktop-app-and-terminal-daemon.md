# D41. Desktop app, terminal daemon and updates

[Back to the decision index](../decisions.md)

KanbanShift Desktop is three programs in one installer. Each can end without the next one.

| Program | Does | Ends when |
|---|---|---|
| Window (`desktop/`, Electron) | Shows the page of the backend. Nothing else | The user closes it |
| Backend (`backend/`, C#) | Everything of KanbanShift, and the icon next to the clock | The user chooses **Stop KanbanShift** |
| Terminal daemon (`terminal-daemon/`, Node and `node-pty`) | Holds the pseudo terminals of the agent CLIs | It has no terminal left for 60 seconds |

**Closing the window stops no work.** Workflow steps, the MCP proxy and workspace leases live in the backend. **Stop KanbanShift** asks whether terminal agents go on or stop too. **Open in browser** in the same menu shows the same page in a browser.

**The window has no rights.** Sandbox and context isolation are on, it only opens loopback HTTP addresses of its own backend (`desktop/src/navigation.ts`), and the page gets a small fixed interface (`window.kanbanshiftDesktop` in `desktop/src/contract.ts`, exposed by `desktop/src/preload.ts`):
- Identity: `platform` (`'win32' | 'darwin'`), `version`.
- Language: `initialLanguage` (synchronous `desktop:initial-language` before page load so first paint matches the saved choice), `getLanguage()`, `setLanguage(language)`.
- Updates: `getUpdate()`, `checkForUpdate()`, `installUpdate()`, `cancelUpdate()`, `getUpdateMode()`, `setUpdateMode(mode)`, `onUpdate(listener)`.
- Notifications: `notify(note)`, `onOpenTicket(listener)`.
- Local dictation: `dictation` (`getStatus()`, `importModel(sha256)`, `downloadModel()`, `openMicrophone()`, `transcribe(audio, language)`, `cancel()`, `onProgress(listener)`).

In `desktop/src/main.ts`, `isPage` and `requirePage` restrict every IPC handler (except pre-load `desktop:initial-language`, which returns no secret) to the top-level frame of the exact backend `origin`. Pop-out windows for backend `/api/*` files (`decideNewWindow` in `desktop/src/navigation.ts`) strip `preload` and `additionalArguments`, so they cannot access `window.kanbanshiftDesktop`. `navigation.ts` rejects credentialed or non-web URLs, allows only `clipboard-read` and `clipboard-sanitized-write` passively (plus gated audio), and denies device permissions.

Links and redirects keep the workspace in the main window. External links open in the system browser, and backend files can open in a separate window.

*Compatibility note:* `frontend/src/lib/desktop.ts` does not yet include `dictation` on its `KanbanShiftDesktop` type; `frontend/src/features/dictation/dictationContract.ts` accesses the bridge via the runtime guard `getDesktopDictation()`.

**The daemon** listens on a named pipe or a Unix socket of the user. Both sides prove a token from a private file with HMAC, and the protocol has a number. After a crash or an update of the backend, the new one asks the daemon for its terminals before it marks anything as interrupted, and takes back their leases, ports and MCP grants. "Cannot tell" never counts as "ended". Output stays in memory only (D33). Without the daemon beside it, for example in a development build, the backend runs the terminals itself.

**Sleep.** A terminal agent that is idle for 30 minutes, that nobody looks at and that its CLI can resume is ended and starts again on use. It never sleeps while it waits for an approval or an answer, has a background command, a child process or a queued message, or while the right to write changes hands. An unknown state counts as busy.

**Checkpoints.** Before each writing turn the workspace is saved under a Git ref of its own. The branch, the index and the files stay as they are. A restore saves the current state first. Each ticket keeps 50.

## Language and installer

KanbanShift ships its own English (`en`) and Vietnamese (`vi`) texts (`desktop/src/locales/en.json`, `desktop/src/locales/vi.json`). `electronLanguages: [en-US]` in `desktop/electron-builder.yml` avoids bundling ~48 MB of unused Chromium locale files.

The selected language is saved as plain `en` or `vi` in `<userData>/language.txt` (`LANGUAGE_FILE` in `desktop/src/language.ts`, under `%LOCALAPPDATA%\KanbanShift Desktop\` on Windows via `useDataFolder()` in `desktop/src/settings.ts`).

- **Windows installer (NSIS):** `nsis.installerLanguages: [en_US, vi_VN]` in `desktop/electron-builder.yml`, with `desktop/build/installer.nsh` and `desktop/build/installer.vi.nsh`. In `preInit`, `MUI_LANGDLL_DISPLAY` prompts once per user (English selected by default) when `language.txt` is absent, the install is not silent, and it is not an update. Canceling aborts without writing anything; `customInstall` writes `language.txt` only after files are placed. Silent installs default to English.
- **macOS:** No installer prompt exists, so `LanguageSetting.current` returns `{ language: 'en', ask: true }` when `language.txt` is absent or invalid. `frontend/src/app/LanguagePicker.tsx` prompts before showing the workspace and persists via `setLanguage`.
- **Changing later:** **Settings → General** (`frontend/src/features/settings/GeneralSettings.tsx`) calls `setLanguage`, which writes `language.txt` and rebuilds the Electron menu (`setMenu(language)` in `desktop/src/menu.ts`) without restarting.

## Local dictation

Dictation is optional, on-device speech-to-text (`desktop/src/dictation.ts`, `desktop/src/whisper.ts`, `desktop/src/modelDownload.ts`, `desktop/src/microphone.ts`). It never falls back to browser online speech recognition, never submits the chat draft automatically, and never logs audio or transcript text.

- **Engine and model:** Uses a user-installed `whisper.cpp` binary (`whisper-cli.exe` on Windows, `whisper-cli` on macOS) found on absolute `PATH` entries (plus `/opt/homebrew/bin` and `/usr/local/bin` on macOS) and spawned with a strict environment allowlist (`whisper.ts`). Only multilingual GGML models are accepted (`MODEL_MARK = 0x67676d6c`, vocabulary `>= 51_865`; English-only `.en` models fail with `language`). Models are stored as `<userData>/dictation/model-<sha256>.bin`, verified against SHA-256 when installed, and re-hashed if size or `mtimeMs` changes.
- **Model setup:** `importModel(sha256)` opens an OS file dialog (`pickModel()`); the page never supplies a file path. The only network call in dictation is user-confirmed `downloadModel()`, which fetches the pinned `ggml-base.bin` commit (147,951,465 bytes, SHA-256 pinned) from `huggingface.co` (`MODEL_SOURCE` in `desktop/src/modelDownload.ts`). Manual redirects must stay on HTTPS `huggingface.co`/`hf.co` hosts with no credentials or custom ports, `accept-encoding: identity` enforces exact byte length, and the temp file is renamed atomically only after SHA-256 verification.
- **Audio and lifecycle:** Accepts 16-bit mono PCM at 16 kHz (`DICTATION_SAMPLE_RATE = 16_000`), max 120 seconds (`DICTATION_MAX_SECONDS = 120`). Silent input returns `empty` without invoking the engine. Recognition writes a temporary `0o600` WAV inside `<userData>/dictation/work-*`, deleted in `finally` and swept on startup (`removeLeftovers()`). Only one task runs at a time (`busy` otherwise). Navigation, reload, or unmount calls `cancel()`, and `will-quit` awaits `dictation.close()` (up to 5 seconds) so temporary audio is removed.
- **Microphone gate:** `MicrophoneGate` (`desktop/src/microphone.ts`) opens for 10 seconds only after `openMicrophone()` succeeds with `navigator.userActivation.isActive` (checked in `desktop/src/preload.ts`) and OS approval (`askForMediaAccess('microphone')` on macOS using `NSMicrophoneUsageDescription` and `com.apple.security.device.audio-input` in `desktop/build/entitlements.mac.plist`; `getMediaAccessStatus('microphone')` on Windows). Only audio in the main frame of the backend's own page is permitted; camera, screen, and child windows are always denied.
- **UI:** `DictationControl` and `DictationSetupPanel` (`frontend/src/features/dictation/`) mount inside `ChatLanding.tsx` (`ProjectChat`).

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
