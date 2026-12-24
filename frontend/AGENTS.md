# Frontend rules (React + TypeScript)

Applies to `frontend/`. The root [`AGENTS.md`](../AGENTS.md) still applies. UI work follows [`docs/ui-guidelines.md`](../docs/ui-guidelines.md) and D3.

## Style
- One statement per line, braces on every `if`. Keep components small and typed.
- Use design tokens (CSS variables in `src/styles/`), never raw colors. Contrast tests fail on low-contrast pairs.
- Icons are Lucide. A status always shows an icon **and** text. Everything is keyboard reachable with a visible focus ring.
- Strict CSP (D12): no inline styles or `unsafe-inline`; use classes or the per-request style nonce. Only `@pierre/diffs` may set `style` attributes.

## Structure (D21)
- Each domain lives in `src/features/<feature>/` and owns its API types and request functions.
- All HTTP goes through `src/lib/api.ts` (CSRF). Reusable primitives live in `src/shared/ui/`.
- Live updates use SignalR; commands and snapshots use REST.

## Checks
- `npm run lint`, `npm run typecheck`, `npm test -- --run`, `npm run build`, or `..\tools\verify.ps1 -Scope web`.
- Playwright E2E runs against the real host: `..\tools\verify.ps1 -E2E`.
- Keep the initial bundle within the budget checked by `e2e/perf.mjs`; lazy-load heavy views.
