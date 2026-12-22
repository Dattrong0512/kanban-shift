---
name: verify
description: Run the KanbanShift local verification gate (lint, typecheck, unit tests, builds, .NET tests) and report real results. Use before saying a change is done.
---

# Verify a change

1. Pick the scope from the files you changed:
   - only `frontend/` → `.\tools\verify.ps1 -Scope web`
   - only `backend/` or `tests/` → `.\tools\verify.ps1 -Scope dotnet`
   - both, or workflow / terminal / browser behaviour → `.\tools\verify.ps1 -E2E`
2. Run it from the repository root in PowerShell. Long runs (over ~2 minutes) go in the background.
3. On failure, read `.artifacts/verify/<step>.log`, find the cause and fix it. Do not skip tests, loosen assertions or raise timeouts.
4. Re-run until it passes, or stop and report what still fails with the log tail.
5. Report: scope run, each step's result, and anything not covered (for example E2E not run).
