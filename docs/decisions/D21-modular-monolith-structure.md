# D21. Modular monolith structure

[Back to the decision index](../decisions.md)

The ASP.NET Core host in `backend/KanbanShift/` is one executable. `AppModules` registers Automation, Git, IssueTracking, McpProxy, Memory, Onboarding, Projects, Providers, Sessions, Terminals, Tickets, Usage, and Workflow. Shared Windows, process, SQLite, security, and hosting code lives in `Infrastructure/`.

Each module keeps implementation classes internal and exposes a public `Contracts` namespace for cross-module calls and events. A module owns its tables. SQLite uses Dapper, one writer connection, ULID identifiers, Unix milliseconds, and embedded transactional SQL migrations. `ArchitectureTests` checks dependency boundaries and table ownership for shared persistence surfaces.

The React app in `frontend/src/` groups domains under `features/`. Each feature owns its API types and request functions. `lib/api.ts` handles HTTP and CSRF for all clients. `shared/ui/` holds reusable UI primitives. The frontend build embeds into the executable, and the browser uses loopback REST for commands and snapshots and SignalR for live updates.

Backend tests in `tests/KanbanShift.Tests/` follow module and infrastructure folders. Integrations that cross module boundaries live under `EndToEnd/`. The [interactive guide](../guide.html#architecture) shows how the host, agent processes, storage, and Atlassian connect.
