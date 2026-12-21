# Ticket workspace

## Workflow
- Run Explain read-only and stream output as it arrives. Keep the completed result visible in Explain.
- Start Plan only after the user moves the ticket to Plan. Require a successful Explain for the current revision and ticket version. Continue through the existing review and verification gates.
- Report a terminal lease as a pause only when a step is actually waiting for it.

## Workspace
- Open a focused, near-full-screen workspace from a card. Keep the Board position when closing.
- Place readable live activity and the native terminal next to the current ticket diff. On narrow windows, switch between panels.
- Reattach an existing terminal immediately. When a supported ticket has a configured workspace, open a normal non-writing terminal where safe. Keep an explicit edit action and normal CLI approvals. Preserve an active process when closing the overlay.
- Add compact token usage using the provider's existing measurements. Keep unavailable metrics explicit.

## Delivery
- Develop workflow, workspace and usage in parallel. Review the combined change, run fake-provider E2E and focused regressions, then run CI.
- Merge the verified change to main, publish according to the repository release procedure, and provide the Windows executable.
