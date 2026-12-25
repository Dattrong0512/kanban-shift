# D37. Formal verification with Z3

[Back to the decision index](../decisions.md)

**What it is.** An agent reads the ticket and the code and writes the important rules as logic: who may do something, allowed states, limits, conditions with a gap. The Z3 solver then looks for a case that breaks a rule. The Verification tab shows it next to the unit and integration tests and Browser QA.

**What a result means.** Z3 checks a model that an AI wrote. "Holds" is a proof about that model and not about the code. The app says so next to the results and shows every model.

**Done needs it.** After the code review passes, the host checks the rules on that exact code. The ticket is Done when every rule holds. A counterexample, an error, a timeout, "unknown" or a ticket without rules waits for the user, who can change the code, check again, or say why formal verification does not apply. That reason is stored and shown. It counts for this exact code; for a ticket without rules it counts for the ticket version. A ticket whose code review was skipped does not get this check and shows **Not verified** (D26). The check uses the provider, model and effort of the ticket's reviewer. The user can also start it earlier, or turn on **Run with every Testing step** for a project (off by default). A result is out of date as soon as the code changes.

**A model cannot cheat easily.**
- The host first asks Z3 whether the assumptions can be true at all. A model that contradicts itself would prove anything, so it is refused.
- The agent gets every counterexample back, at most three rounds. It confirms the case or corrects the model. When a corrected model holds, the first counterexample stays visible as a note.
- An error, a timeout or "unknown" is never shown as a pass.

**Safety.** The agent has read-only tools. Its text reaches Z3 only as declarations, definitions and assertions, because other SMT-LIB commands can write files. KanbanShift adds all other commands. Z3 runs in a Job Object (D9) with limits for time and memory.

**Solver.** The official Z3 release is downloaded after the first start into KanbanShift's own `tools` folder, pinned by version and SHA-256. It is not part of the release (D31).
