# D21. Modular monolith structure

[Back to the decision index](../decisions.md)

The ASP.NET Core host in `backend/KanbanShift/` is one executable. `AppModules` registers Automation, Git, IssueTracking, McpProxy, Memory, Onboarding, Projects, Providers, Sessions, Terminals, Tickets, Usage, and Workflow. Shared Windows, process, SQLite, security, and hosting code lives in `Infrastructure/`.

Each module keeps implementation classes internal and exposes a public `Contracts` namespace for cross-module calls and events. A module owns its tables. SQLite uses Dapper, one writer connection, ULID identifiers, Unix milliseconds, and embedded transactional SQL migrations. `ArchitectureTests` checks dependency boundaries and table ownership for shared persistence surfaces.

The React app in `frontend/src/` groups domains under `features/`. Each feature owns its API types and request functions. `lib/api.ts` handles HTTP and CSRF for all clients. `shared/ui/` holds reusable UI primitives. The frontend build embeds into the executable, and the browser uses loopback REST for commands and snapshots and SignalR for live updates.

Backend tests in `tests/KanbanShift.Tests/` follow module and infrastructure folders. Integrations that cross module boundaries live under `EndToEnd/`. The [interactive guide](../guide.html#architecture) shows how the host, agent processes, storage, and Atlassian connect.

The outbox records successful delivery per handler so retry can resume after a partial failure. Handlers remain idempotent because a crash can occur between a handler's effect and its delivery record. Periodic batches remove completed deliveries after `Outbox__RetentionDays` (default 30). The audit log retains events except for an explicit allowlist of transient notifications. Pending events and dead letters remain available until delivered.

Usage owns the indexed turn data and computes period counts and token totals in SQLite. Request details use stable time and ID ordering within a fixed period. Chart and workflow rollups stream rows through the existing price calculation and accumulate summaries without retaining a copy of the period's raw records.
