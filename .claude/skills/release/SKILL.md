---
name: release
description: Publish a KanbanShift release - version bump, changelog, push to main, green CI, tag and a check of the installers. Only run when the user explicitly invokes /release or asks to release in this session.
disable-model-invocation: true
---

# Release

Run only when the user asked for it in this session. Confirm the target version with the user first.

1. Make sure the working tree holds only the intended change. Run the `verify` skill with `-E2E`.
2. Bump the version and update `CHANGELOG.md`. Update `FEATURES.md` only when what the app can do has changed.
3. Commit and push to `main`. A pull request is not required.
4. Wait for the `ci` run of that commit. Fix failures at the cause and push again. Everyday pushes do not wait for CI, a release does.
5. Follow [`docs/release/checklist.md`](../../../docs/release/checklist.md): tag the green commit on `main` as `vX.Y.Z` to trigger the release workflow.
6. After the workflow publishes, check that the release has the Windows installer, the four Mac files, `latest.yml`, `latest-mac.yml` and `SHA256SUMS.txt`, and that the hash of a downloaded installer matches.
7. Clean up local package copies only if the user asks. Never delete app data or a published release.
8. Report the commit, tag, workflow run and result of the check.
