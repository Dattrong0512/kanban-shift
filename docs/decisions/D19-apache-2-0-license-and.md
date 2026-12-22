# D19. Apache-2.0 license and clean-room development

[Back to the decision index](../decisions.md)

KanbanShift is licensed under Apache-2.0. Development follows a strict clean-room rule with respect to AGPL projects (specifically `kdlbs/kandev` and `Kangentic/kangentic`, both AGPL-3.0): no code, CSS, components, icons, assets, prompt templates, or README prose may be copied. All NuGet and npm dependencies must use Apache-2.0-compatible licenses, pin exact versions, pass automated license checks in CI, and be listed in `THIRD_PARTY_NOTICES.md`.
