# Release checklist (0.1 rc → 1.0)

End-to-end release procedure for KanbanShift from the first release candidate (`v0.1.0-rc.1`) through `v0.1.0` and `v1.0.0`, shipping the portable Windows x64 executable/ZIP (`SHA256SUMS.txt`, `perf.json`) and the `npx kanban-shift` npm launcher.

## Summary of remaining user-only actions

Everything automatable (code, tests, local dry-run, packaging scripts, npm launcher + E2E tests, release workflow + optional disabled-by-default code signing, docs alignment) is prepared on the repository. Only these actions require the repository owner:

1. **Configure the `NPM_TOKEN` repository secret** (`kanban-shift` is already reserved on npm at `0.1.0-alpha.0`; setting `NPM_TOKEN` enables automated `npm publish --provenance` on every `v*` tag).
2. **Decide on code signing** (keep unsigned with SmartScreen guidance for 0.1, or supply signing certificate secrets before 1.0).
3. **Push the release tag** (`v0.1.0-rc.1`, `v0.1.0`, and later `v1.0.0`).
4. **(Optional) Run the clean Windows x64 VM smoke test** against downloaded GitHub Release assets ([smoke-test.md](smoke-test.md); does not block a release).

---

## 1. Pre-release automated gates (verified locally & in CI)

Run from the repository root on `main` before tagging:

```powershell
dotnet format kanban-shift.slnx
$env:CI = 'true'
dotnet restore kanban-shift.slnx --locked-mode
dotnet build kanban-shift.slnx -c Release --no-restore
dotnet test --solution kanban-shift.slnx -c Release --no-build
Remove-Item Env:CI

Push-Location web
npm ci
npx tsc --noEmit -p .
npm run lint
npx vitest run
npm run build
npx --yes license-checker-rseidelsohn@5.0.1 --production --onlyAllow "MIT;ISC;BSD-2-Clause;BSD-3-Clause;Apache-2.0;0BSD;BlueOak-1.0.0;OFL-1.1;CC0-1.0;MIT OR Apache-2.0;Unlicense" --excludePrivatePackages
Pop-Location

pwsh -File tools/release/check-nuget-licenses.ps1
pwsh -File tools/release/package.ps1 -Version 0.1.0-rc.1 -OutDir .artifacts/dist
pwsh -File tools/release/measure.ps1 -Exe .artifacts/dist/kanban-shift-0.1.0-rc.1-win-x64.exe -Report .artifacts/perf.json

Push-Location packaging/npm
$env:KANBANSHIFT_E2E_EXE = (Resolve-Path ../../.artifacts/dist/kanban-shift-0.1.0-rc.1-win-x64.exe).Path
npm test
npm pack --dry-run
Remove-Item Env:KANBANSHIFT_E2E_EXE
Pop-Location

Remove-Item -Recurse -Force .artifacts
```

**Pass criteria:**
- [ ] `main` is green in GitHub Actions CI (`secret-scan` gitleaks + `build-test` including `KANBANSHIFT_E2E=1`, license checks, and `packaging/npm` tests).
- [ ] Zero warnings/errors from build, zero failing tests across `.NET`, `web`, and `packaging/npm`.
- [ ] `measure.ps1` reports all 6 metrics within [performance budget](performance.md).
- [ ] `THIRD_PARTY_NOTICES.md` lists every shipped dependency and versions are pinned in `Directory.Packages.props` and `frontend/package-lock.json`.
- [ ] Re-check Anthropic, OpenAI, and Google subscription policies for third-party CLI orchestration ([D5](../decisions.md#d5-subscription-authentication-and-safeguards)); update defaults or README if policies changed.
- [ ] No generated binaries (`.artifacts/`, `dist/`, `out/`, `publish/`) remain tracked or committed in Git.

---

## 2. Configure `kanban-shift` npm publishing (user action)

The `kanban-shift` package name is **already reserved on npm at `0.1.0-alpha.0`**. `packaging/npm` contains the launcher entrypoint (`bin/kanban-shift.js`, `lib/launcher.js`), `LICENSE`, `README.md`, `checksums.json`, and 13 automated tests. Because `0.1.0-alpha.0` is strictly below `0.1.0-rc.1`, tagging any release publishes cleanly without version collisions.

1. Verify the existing npm reservation and inspect the local tarball contents:
   ```powershell
   Push-Location packaging/npm
   npm view kanban-shift dist-tags   # already reserved at 0.1.0-alpha.0
   npm pack --dry-run                # expect exactly 6 files: LICENSE, README.md, bin/kanban-shift.js, checksums.json, lib/launcher.js, package.json
   Pop-Location
   ```
2. Create an npm **Granular Access Token** with read/write publish access to `kanban-shift` (bypass 2FA for automation/CI) and save it in GitHub:
   - Repository → **Settings → Secrets and variables → Actions → New repository secret**
   - Name: `NPM_TOKEN`

**Pass criteria:**
- [x] `kanban-shift` is reserved on npm (`0.1.0-alpha.0`).
- [ ] `NPM_TOKEN` secret is saved in GitHub Actions so tagging `v0.1.0-rc.1` / `v0.1.0` / `v1.0.0` automatically publishes with `--provenance` and the real SHA-256 baked into `checksums.json` (`next` for pre-releases, `latest` for stable releases).

---

## 3. Code signing decision (user action)

Choose one of the two options below before tagging:

### Option A — Unsigned (default for 0.1 rc / early pre-release)

- No certificate or secrets required.
- The `Sign executable (optional, disabled by default)` step in `.github/workflows/release.yml` is skipped automatically whenever `WINDOWS_SIGNING_CERT_BASE64` or `WINDOWS_SIGNING_CERT_PASSWORD` is absent.
- Users verify the SHA-256 checksum against `SHA256SUMS.txt` and bypass SmartScreen via **More info → Run anyway** or `Unblock-File .\kanban-shift.exe` (documented in [INSTALL.md](INSTALL.md) and `README.md`).

### Option B — Authenticode code signing via `signtool` in `release.yml` (recommended before 1.0)

- Acquire a Windows Authenticode code-signing certificate (OV/EV PFX or CI-compatible signing provider). Do **not** commit any `.pfx` or password to Git.
- Encode the `.pfx` file to Base64 locally (copy straight to clipboard without writing plaintext secrets inside the repo):
  ```powershell
  [Convert]::ToBase64String([IO.File]::ReadAllBytes('C:\secure\kanbanshift-codesign.pfx')) | Set-Clipboard
  ```
- Configure GitHub Actions repository secrets (**Settings → Secrets and variables → Actions**):
  - Secret `WINDOWS_SIGNING_CERT_BASE64`: Base64 contents of the `.pfx` file.
  - Secret `WINDOWS_SIGNING_CERT_PASSWORD`: PFX passphrase.
  - Optional variable `WINDOWS_SIGNING_TIMESTAMP_URL`: RFC 3161 timestamp server URL (defaults to `http://timestamp.digicert.com`).
- When both secrets are set, `.github/workflows/release.yml` automatically signs `.artifacts/publish/kanban-shift.exe` with `signtool sign /fd SHA256 /td SHA256 /tr <timestamp-url>` and verifies it with `signtool verify /pa` **before** packaging the `.zip` and computing `SHA256SUMS.txt` and npm `checksums.json`.

**Pass criteria:**
- [ ] Decision recorded (Option A unsigned for 0.1, or Option B secrets configured and `Get-AuthenticodeSignature .\kanban-shift-<v>-win-x64.exe` returns `Status: Valid`).

---

## 4. Tag and publish Release Candidate `v0.1.0-rc.1` (user action)

1. Confirm `main` is up to date and CI is green:
   ```powershell
   git checkout main
   git pull origin main
   git status
   ```
2. Create and push the annotated release candidate tag (never force-push):
   ```powershell
   git tag -a v0.1.0-rc.1 -m "KanbanShift 0.1.0-rc.1"
   git push origin v0.1.0-rc.1
   ```

**Pass criteria:**
- [ ] GitHub Actions `release` workflow finishes green (`secret-scan` + `release`).
- [ ] GitHub Pre-release `v0.1.0-rc.1` exists with all 4 assets:
  - `kanban-shift-0.1.0-rc.1-win-x64.exe`
  - `kanban-shift-0.1.0-rc.1-win-x64.zip`
  - `SHA256SUMS.txt`
  - `perf.json`
- [ ] `perf.json` is within budget.
- [ ] If `NPM_TOKEN` is set, `npm view kanban-shift@0.1.0-rc.1` exists under the `next` tag.

---

## 5. Clean-machine smoke test on a Windows x64 VM (D31, optional)

**Optional — does not block promoting a release candidate or cutting `v0.1.0` / `v1.0.0`.** If you want extra verification on a clean Windows x64 VM (no `.NET`, no `Node.js`, Defender enabled at default settings), follow [smoke-test.md](smoke-test.md):

1. In the VM browser, download `kanban-shift-0.1.0-rc.1-win-x64.exe`, `kanban-shift-0.1.0-rc.1-win-x64.zip`, and `SHA256SUMS.txt` from the `v0.1.0-rc.1` GitHub Release, plus `tools/release/smoke-test.ps1` from the same tag.
2. Run the automated smoke test in Windows PowerShell 5.1:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\smoke-test.ps1 -Exe .\kanban-shift-0.1.0-rc.1-win-x64.exe -Sums .\SHA256SUMS.txt -Report .\smoke-results.md
   ```
3. Run manual checks **M1–M8** in [smoke-test.md](smoke-test.md) (SmartScreen on exe and zip, browser sign-in, single-instance second launch, ticket run with Git + agent CLI, Task Manager kill → zero orphan children, Defender scan, `kanban-shift stop`).
4. Paste `smoke-results.md` and manual M1–M8 outcomes into `docs/release/smoke-test.md` via a PR to `main`.

**Optional verification targets:**
- [ ] `smoke-test.ps1` exits `0` with **zero `FAIL` rows** (`No .NET on PATH` = PASS, `No Node.js on PATH` = PASS, `SHA-256` = PASS, `ZoneId=3` recorded, `doctor` SQLite+FTS5 & `sqlite-vec` = PASS, all extraction/lock/tamper failure scenarios = PASS, Defender = PASS).
- [ ] Manual checks **M1–M8** pass and are recorded in `docs/release/smoke-test.md`.

---

## 6. Fix loop (if an optional smoke test or verification check fails)

1. Fix each failure on a feature branch, add regression tests, open a PR into `main`, and merge once CI is green.
2. Push the next release candidate tag:
   ```powershell
   git checkout main
   git pull origin main
   git tag -a v0.1.0-rc.2 -m "KanbanShift 0.1.0-rc.2"
   git push origin v0.1.0-rc.2
   ```
3. If running the optional clean VM check, revert the VM to its `clean-base` snapshot and re-run step 5.

---

## 7. Promote to `v0.1.0` (user action)

Once `v0.1.0-rc.N` (or `main`) passes the automated release workflow and any optional checks you chose to run:

1. Tag and push `v0.1.0`:
   ```powershell
   git checkout main
   git pull origin main
   git tag -a v0.1.0 -m "KanbanShift 0.1.0"
   git push origin v0.1.0
   ```
2. Verify the published release and distribution channels:
   ```powershell
   # Verify downloaded exe hash against SHA256SUMS.txt
   Get-FileHash .\kanban-shift-0.1.0-win-x64.exe -Algorithm SHA256

   # Verify npx launcher (on a Windows x64 machine with Node.js 18+)
   npx kanban-shift@0.1.0 --version
   npx kanban-shift@0.1.0 doctor
   cd <any-git-repo>; npx kanban-shift@0.1.0 .
   ```
3. Right after tagging a `v0.Y.0` release, bump the development versions on `main`:
   - `backend/KanbanShift/KanbanShift.csproj` `<Version>` to `0.(Y+1).0-dev`.
   - `frontend/package.json` (and `frontend/package-lock.json` via `npm version 0.(Y+1).0 --no-git-tag-version` in `frontend/`) to `0.(Y+1).0`.

**Pass criteria:**
- [ ] GitHub Release `v0.1.0` (non-prerelease) has all 4 assets (`.exe`, `.zip`, `SHA256SUMS.txt`, `perf.json`) and green workflow.
- [ ] `npx kanban-shift@0.1.0` downloads, verifies SHA-256, runs `doctor`, opens `.` cleanly, and exits with zero orphan processes on Ctrl+C.

---

## 8. Path to Release `v1.0.0` (M12 completion)

Before tagging `v1.0.0`:

- [ ] All remaining feature branches planned for 1.0 are merged to `main` and CI is green.
- [ ] `README.md`, `docs/release/INSTALL.md`, `docs/cli-compatibility.md`, and `FEATURES.md` match the shipped code and reflect the target release version.
- [ ] Code signing decision for 1.0 is finalized (Option B recommended before 1.0 to eliminate SmartScreen warnings for new users).
- [ ] Subscription policies ([D5](../decisions.md#d5-subscription-authentication-and-safeguards)) re-verified.
- [ ] Optional: push `v1.0.0-rc.1` first if you want a pre-release verification pass (including an optional clean VM smoke test per [smoke-test.md](smoke-test.md)):
  ```powershell
  git checkout main
  git pull origin main
  git tag -a v1.0.0-rc.1 -m "KanbanShift 1.0.0-rc.1"
  git push origin v1.0.0-rc.1
  ```
- [ ] Tag and push `v1.0.0`:
  ```powershell
  git checkout main
  git pull origin main
  git tag -a v1.0.0 -m "KanbanShift 1.0.0"
  git push origin v1.0.0
  ```
- [ ] Verify post-release:
  ```powershell
  npx kanban-shift@latest --version    # prints 1.0.0
  npx kanban-shift@latest doctor
  ```
