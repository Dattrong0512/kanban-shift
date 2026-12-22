# Release checklist

## Verify the release candidate

Use a clean Windows x64 checkout and the SDK version in `global.json`. Run the frontend build before the backend build so the test host embeds the current browser assets.

```powershell
$env:CI = 'true'

Push-Location frontend
npm ci
npm run lint
npm run typecheck
npm test -- --run --maxWorkers=4
npm run build
npx playwright install --only-shell chromium
Pop-Location

dotnet restore kanban-shift.slnx --locked-mode
dotnet format whitespace kanban-shift.slnx --verify-no-changes
dotnet build kanban-shift.slnx -c Release --no-restore
$env:KANBANSHIFT_E2E = '1'
dotnet test --solution kanban-shift.slnx -c Release --no-build
Remove-Item Env:KANBANSHIFT_E2E
node frontend/e2e/perf.mjs --strict
Remove-Item Env:CI
```

- [ ] CI passes all backend test shards, browser E2E, frontend checks, dependency license checks, and the secret scan.
- [ ] The fresh-install and upgrade migration tests pass.
- [ ] The browser performance checks pass. The installer measurements meet the [performance budgets](performance.md).
- [ ] The changelog, installation guide, CLI compatibility table, and third-party notices match the release.

## Package and verify

Set `$version` to the intended release version, without the leading `v`.

```powershell
pwsh -File tools/release/check-nuget-licenses.ps1
pwsh -File tools/release/package.ps1 -Version $version -OutDir .artifacts/dist
$exe = Join-Path .artifacts/dist "kanban-shift-$version-win-x64.exe"
pwsh -File tools/release/measure.ps1 -Exe $exe -Report .artifacts/perf.json

$env:KANBANSHIFT_E2E_EXE = (Resolve-Path $exe).Path
Push-Location packaging/npm
npm test
npm pack --dry-run
Pop-Location
Remove-Item Env:KANBANSHIFT_E2E_EXE
```

- [ ] Verify that the Windows x64 ZIP, portable EXE, and `SHA256SUMS.txt` match.
- [ ] Launch the portable EXE on Windows. Sign in through the local browser and check that the UI loads.
- [ ] Check that the first interactive launch places **KanbanShift** on the desktop. Double-click it after stopping the server and confirm that it starts the app again.
- [ ] Open the interactive guide as a local HTML file. Check the workflow buttons and architecture links by keyboard.
- [ ] Run the optional [clean Windows smoke test](smoke-test.md) when the native dependencies, packaging, or startup path changes.

## Publish

A maintainer publishes by pushing the intended `v<version>` tag after the checks pass. The tagged commit must be on `main` and have a green `ci` run; the release workflow waits for that run and stops if it fails. When the run covered the full suite, the release skips re-running the tests. The release workflow builds, packages, and uploads the Windows artifacts. Configure the npm publish credential before tagging if the launcher should also be published. Configure the signing certificate secrets before tagging if the release should be signed.

Check the GitHub Release assets and their hashes. Verify `npx kanban-shift@<version> --version` and `npx kanban-shift@<version> doctor` after the npm package is live. Confirm that the package appears under the intended npm distribution tag.
