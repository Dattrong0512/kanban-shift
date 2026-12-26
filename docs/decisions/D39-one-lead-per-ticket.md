# D39. One Lead per ticket, with a model that the user can change

[Back to the decision index](../decisions.md)

**One logical session.** The same agent, the Lead, explains, plans, implements, answers in the chat and does the rework of a ticket. There is no separate planner, plan reviewer or chat agent. A logical session can have several native sessions of the CLIs behind it, and the chat shows them as one conversation.

**The user changes provider, model and effort in the chat input at any time.** The choice belongs to the ticket and does not change the project defaults, the reviewers or workers that already run.
- A running turn keeps its model. The new choice shows as pending and counts from the next turn.
- The same provider goes on in its native session. Another provider, a session that no longer fits the ticket version, or other permissions start a new native session with a structured handoff (D40).
- The host checks that the model is available and has the effort level. When the first turn with a new choice fails, the last working choice comes back and the ticket says why. The app never changes the main model on its own.
- A change of model does not invalidate a plan, tests or a review.

Each run records its provider, model, effort and usage. The Agents panel shows them with the history of changes.

**While a step writes,** the chat only reads until the user chooses who writes (D43).

**Permissions follow the step, not the model.** Explain, Plan and Code Review are read-only. Implement uses the approval level of the ticket (D15).
