# D43. One writer, many readers

[Back to the decision index](../decisions.md)

Each workspace has one writer (D17). While a workflow step writes, the chat runs beside it and only reads, on a fork of the conversation where the CLI can fork.

When a chat message needs to change files meanwhile, the user chooses:

| Choice | Result |
|---|---|
| **Run after workflow** | The message waits in SQLite and runs when the workflow is done. After a failure the app asks again |
| **Pause & take over** | The chat gets the right to write at the next safe point |
| **Tell the running agent** | The message goes to the agent that writes now |
| **Cancel** | Nothing happens |

**Pause & take over** goes in this order:
1. No new tool starts. The running one ends by itself.
2. The safe point: no tool, no background command and no `index.lock`.
3. The turn ends and its process lets go of the workspace.
4. A checkpoint is saved (D41). When that fails, nothing changes hands and the workflow goes on.
5. The lease moves in one transaction and the workflow is **Paused**.

Nothing times out into a stop. The app shows what it waits for, and the user can keep waiting or cancel. Tests and teams are waited for, never cut. A plan cannot be taken over, because it writes nothing.

**Resume Workflow** is a click of the user. It waits for the chat, gives the lease back and tells the agent what the chat changed. When the fingerprint (D6) differs, Testing, Code Review and the approval of changed tests start again.

**Run Workflow while the chat writes** waits for the chat turn and then goes on by itself. The wait can be canceled.

The state is in SQLite and survives a restart. A manual agent terminal keeps **Hand back** (D33), and workspace shells never lock anything.

Limit: a CLI that runs a tool without asking the host can start one more tool in the moment between two tools. The safe point is checked again before the turn ends.
