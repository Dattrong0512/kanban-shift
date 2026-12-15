# Release checklist

For every release tag `vX.Y.Z` (and release candidates `vX.Y.Z-rc.N`).

## Before tagging

- [ ] `main` is green in CI (build, tests, gitleaks, npm + NuGet license checks).
- [ ] `THIRD_PARTY_NOTICES.md` lists every new dependency; versions are pinned.
- [ ] Re-check the Anthropic and OpenAI subscription policies for third-party tools
      ([subscription-policy.md](../poc/subscription-policy.md)); update defaults or the README if anything changed.
- [ ] Local dry run: `pwsh tools/release/package.ps1 -Version X.Y.Z` and
      `pwsh tools/release/measure.ps1 -Exe dist/kanban-shift-X.Y.Z-win-x64.exe` are within budget
      ([performance.md](performance.md)).

## Tag and publish

- [ ] Push a release candidate tag first: `git tag vX.Y.Z-rc.1 && git push origin vX.Y.Z-rc.1`. The workflow publishes a
      GitHub pre-release (npm `next` tag when `NPM_TOKEN` is set, no WinGet PR).
- [ ] Release assets: `.exe`, `.zip`, `SHA256SUMS.txt`, `winget-manifests.zip`, `perf.json`.

## Clean-machine smoke test (D31, required)

- [ ] Run [smoke-test.md](smoke-test.md) on a clean Windows x64 machine against the pre-release assets.
- [ ] Record the results in `smoke-test.md` (or the release notes). Any FAIL blocks the release.

## Release

- [ ] Tag the same commit `vX.Y.Z` and push it. The workflow publishes the release, npm `latest` and the WinGet PR when
      the tokens are set.
- [ ] Check that `npx kanban-shift@X.Y.Z` downloads, verifies and starts the exe.
