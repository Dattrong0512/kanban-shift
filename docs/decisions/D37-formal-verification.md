# D37. Formal verification with Z3

[Back to the decision index](../decisions.md)

**What it is.** An agent reads the ticket and the code and writes the important rules as logic: who may do something, allowed states, limits, conditions with a gap. The Z3 solver then looks for a case that breaks a rule. The Test tab shows it next to the unit and integration tests and Browser QA.

**What a result means.** Z3 checks a model that an AI wrote. "Holds" is a proof about that model and not about the code. The app says so next to the results and shows every model.

**It informs only.** It never changes the workflow or the Done gate. The user starts it, or turns on **Run with every Testing step** for a project (off by default). A result is out of date as soon as the code changes.

**A model cannot cheat easily.**
- The host first asks Z3 whether the assumptions can be true at all. A model that contradicts itself would prove anything, so it is refused.
- The agent gets every counterexample back, at most three rounds. It confirms the case or corrects the model. When a corrected model holds, the first counterexample stays visible as a note.
- An error, a timeout or "unknown" is never shown as a pass.

**Safety.** The agent has read-only tools. Its text reaches Z3 only as declarations, definitions and assertions, because other SMT-LIB commands can write files. KanbanShift adds all other commands. Z3 runs in a Job Object (D9) with limits for time and memory.

**Solver.** The official Z3 release is downloaded after the first start into KanbanShift's own `tools` folder, pinned by version and SHA-256. It is not part of the release (D31).
