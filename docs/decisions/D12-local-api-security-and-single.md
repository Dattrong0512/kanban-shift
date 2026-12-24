# D12. Local API security and single instance

[Back to the decision index](../decisions.md)

The local server binds exclusively to `127.0.0.1` with no remote flag and no CORS; browser authentication uses a single-use 256-bit bootstrap token (60-second expiry) exchanged for an in-memory `HttpOnly; SameSite=Strict` session cookie with exact Host/Origin validation, CSRF protection, strict CSP, and sanitized Markdown rendering. A per-user Named Mutex enforces a single instance and a user-ACL Named Pipe only accepts `OpenBrowser` requests (never returning tokens). Secrets, cookies, and authorization headers are redacted and never logged.

The content security policy has one exception for styles: `style-src-attr 'unsafe-inline'`. The diff library sets the color of each code token in a `style` attribute. The exception covers attributes only. `<style>` elements still need the nonce of the page, scripts are only allowed from the app itself, and no diff text is ever inserted as HTML.
