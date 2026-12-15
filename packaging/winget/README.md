# WinGet manifests

Templates for the `Dattrong0512.KanbanShift` portable package. The release workflow renders them with the real version,
download URL and SHA-256 (`node render.mjs <version> <sha256> <outDir>`) and attaches them to the GitHub release.

Publishing to the community repository (`microsoft/winget-pkgs`):

- **Automatic:** add a classic PAT with `public_repo` scope as the `WINGET_TOKEN` repository secret; the release
  workflow then runs `wingetcreate submit`, which opens the pull request for you.
- **Manual:** download `winget-manifests.zip` from the release, then `wingetcreate submit --token <PAT> <folder>` or open a
  PR to `microsoft/winget-pkgs` with the folder. Validate locally first with `winget validate --manifest <folder>`.

After the PR is merged: `winget install Dattrong0512.KanbanShift`, then run `kanban-shift`.
