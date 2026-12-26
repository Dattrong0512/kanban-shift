# D12. Local API security and single instance

[Back to the decision index](../decisions.md)

The local server binds exclusively to `127.0.0.1` with no remote flag and no CORS; browser authentication uses a single-use 256-bit bootstrap token (60-second expiry) exchanged for an in-memory `HttpOnly; SameSite=Strict` session cookie with exact Host/Origin validation, CSRF protection, strict CSP, and sanitized Markdown rendering. A per-user Named Mutex enforces a single instance and a user-ACL Named Pipe only accepts `OpenBrowser` requests (never returning tokens). Secrets, cookies, and authorization headers are redacted and never logged.

The content security policy has one exception for styles: `style-src-attr 'unsafe-inline'`. The diff library sets the color of each code token in a `style` attribute. The exception covers attributes only. `<style>` elements still need the nonce of the page, scripts are only allowed from the app itself, and no diff text is ever inserted as HTML.

**Background process.** A start from a terminal hands the server to a process without a window and gives the terminal back. The icon next to the clock opens the app or a browser, or stops the server. It belongs to the backend, so it is there while the window is closed (D41). A double-click opens no terminal (`consoleAllocationPolicy` in the manifest, Windows 11 24H2; older versions show one for a moment). `--no-browser` stays in the terminal and shows the events. When a start fails and there is no terminal, a dialog shows the reason.

**macOS:** a locked file and a socket in the user's cache folder (`getconf DARWIN_USER_CACHE_DIR`; a socket path below the home folder can be too long) replace the mutex and the pipe, and the icon is in the menu bar.
