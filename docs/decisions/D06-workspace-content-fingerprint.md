# D6. Workspace content fingerprint

[Back to the decision index](../decisions.md)

Workspace state is fingerprinted as a Git tree hash computed via a temporary copy of `<gitdir>/index` (`GIT_INDEX_FILE=<tmp> git add -A -- .` followed by `git write-tree`, falling back to `read-tree HEAD` or an empty index) without touching the real index. Copying the index preserves stat cache and runs at `git status` speed; computations are coalesced per workspace and warn on unignored untracked files over 50 MB without modifying `.gitignore`. Fingerprints are captured at the start and end of Testing and Review and before Done so any change marks stale results automatically.
