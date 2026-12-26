# D2. Windows x64 and macOS

[Back to the decision index](../decisions.md)

KanbanShift runs on Windows x64 and on macOS 15 or newer (Apple silicon and Intel). Each release has an installer per platform (D31, D41). Linux and Windows ARM64 are deferred.

There is one code base and no platform layer of interfaces. A class that touches the system asks `OperatingSystem.IsWindows()` or `IsMacOS()` where it does. Code for macOS alone is in `Infrastructure/MacOs/`. The platform analyzer (CA1416) reports a call that does not exist on the other system.

| Need | Windows | macOS |
|---|---|---|
| End a child and all it started (D9) | Job Object | `ProcessTree`: a session per child, its descendants, and a mark in the environment |
| End the children when KanbanShift is killed | Job Object closes | `ProcessGuard`: a small shell that waits on a pipe |
| Interactive terminal (D33) | ConPTY | Pseudo terminal (`MacTerminal`) |
| Secrets (D5, D13) | Credential Manager | Login keychain through `/usr/bin/security` |
| One instance (D12) | Named mutex and pipe | Locked file and socket in the user's cache folder of macOS |
| Icon to open and stop (D12) | Next to the clock | Menu bar |
| App window (D41) | Installer for the user, without administrator rights | DMG, or ZIP for updates |
| Approved commands and hooks (D10) | `cmd.exe` | `/bin/sh` |
| Codex sandbox (D15) | Needs a setup, checked first | Seatbelt, part of macOS |

`security` is used instead of the Keychain API because an item belongs to the build that created it: after every update macOS would ask for the password again. Secrets go through its standard input, never through arguments.

Build for another platform with `-p:KanbanShiftRid=osx-arm64`. NuGet lock files are per platform. Without a certificate the Mac app is signed ad hoc and not notarized.
