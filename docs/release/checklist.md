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

foreach ($folder in 'terminal-daemon', 'desktop')
{
    npm ci --prefix $folder
    npm run typecheck --prefix $folder
    npm test --prefix $folder
}

dotnet restore kanban-shift.slnx --locked-mode
dotnet format whitespace kanban-shift.slnx --verify-no-changes
dotnet build kanban-shift.slnx -c Release --no-restore
$env:KANBANSHIFT_E2E = '1'
$env:KANBANSHIFT_TEST_DAEMON = Resolve-Path terminal-daemon/dist
npm run test:e2e --prefix desktop
dotnet test --solution kanban-shift.slnx -c Release --no-build
Remove-Item Env:KANBANSHIFT_E2E, Env:KANBANSHIFT_TEST_DAEMON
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
pwsh -File tools/release/package.ps1 -Version $version
pwsh -File tools/release/measure.ps1
```

- [ ] Install `.artifacts/dist/kanban-shift-desktop-<version>-win-x64.exe` on Windows and check that the window opens and is signed in.
- [ ] Close the window while a terminal agent runs, open it again and find the same terminal.
- [ ] Install the version before, then this one, and check that the tickets are there.
- [ ] When the protocol of the terminal daemon changed, `terminalProtocol` in `desktop/electron-builder.yml` changed too (a test checks it).
- [ ] Open the interactive guide as a local HTML file. Check the workflow buttons and architecture links by keyboard.
- [ ] Run the optional [clean Windows smoke test](smoke-test.md) when the native dependencies, packaging, or startup path changes.

## Publish

A maintainer publishes by pushing the intended `v<version>` tag after the checks pass. The tagged commit must be on `main` and have a green `ci` run; the release workflow waits for that run and stops if it fails. When the run covered the full suite, the release skips re-running the tests. The workflow builds the installers for Windows and both kinds of Mac and creates the GitHub Release. A version like `1.2.3-rc.1` becomes a pre-release, which the updates of normal users never see.

If GitHub cancels the packaging job while it waits for a macOS 26 runner, run the release workflow from `main` with the existing tag. It builds the same verified commit on a macOS 15 runner.

Signing needs these repository secrets. Without them the installers are not signed, and a Mac only links to a new version.

| Secret | For |
|---|---|
| `WINDOWS_SIGNING_CERT_BASE64`, `WINDOWS_SIGNING_CERT_PASSWORD` | Windows certificate (`.pfx` as Base64) |
| `MAC_SIGNING_CERT_BASE64`, `MAC_SIGNING_CERT_PASSWORD` | Developer ID Application certificate (`.p12` as Base64) |
| `APPLE_ID`, `APPLE_APP_SPECIFIC_PASSWORD`, `APPLE_TEAM_ID` | Notarization |

Check the files of the release and their hashes, then **Settings → Updates → Check now** in the version before.
