import { useState } from "react";
import { FileDown, Pencil, XCircle } from "lucide-react";
import { ApiError } from "../../lib/api";
import { exportPlan, type Plan } from "../../lib/workflow";

const button =
  "inline-flex h-7 items-center gap-1 rounded-card border border-border px-2 text-[12px] font-semibold hover:bg-muted disabled:opacity-50";

interface Props {
  ticketId: string;
  plan: Plan;
  canEdit: boolean;
  busy: boolean;
  onSave: (markdown: string) => Promise<boolean>;
}

/** D16: the plan (shown as plain text), editing it as a new version that is reviewed again, and the manual export to the repo. */
export function PlanSection({ ticketId, plan, canEdit, busy, onSave }: Props) {
  const [draft, setDraft] = useState<string | null>(null);
  const [confirmExport, setConfirmExport] = useState(false);
  const [exported, setExported] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  const save = async () => {
    if (draft !== null && (await onSave(draft))) {
      setDraft(null);
    }
  };

  const doExport = async () => {
    setError(null);

    try {
      const r = await exportPlan(ticketId);
      setExported(r.path);
      setConfirmExport(false);
    } catch (e) {
      setError(
        e instanceof ApiError ? e.message : "Could not export the plan.",
      );
    }
  };

  return (
    <section aria-label="Plan" className="border-b border-border p-3">
      <div className="mb-2 flex items-center gap-2">
        <h3 className="text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">
          Plan v{plan.version} ·{" "}
          {plan.status === "approved" ? "approved" : "draft"}
          {plan.createdBy === "user" ? " · edited by you" : ""}
        </h3>
        {draft === null && (
          <div className="ml-auto flex gap-2">
            <button
              type="button"
              disabled={!canEdit || busy}
              onClick={() => setDraft(plan.markdown)}
              className={button}
              title={
                canEdit
                  ? "Edit the plan; it is reviewed again"
                  : "Stop the running step to edit the plan"
              }
            >
              <Pencil aria-hidden="true" className="size-3.5" /> Edit plan
            </button>
            <button
              type="button"
              disabled={busy}
              onClick={() => setConfirmExport(true)}
              className={button}
            >
              <FileDown aria-hidden="true" className="size-3.5" /> Export to
              repo
            </button>
          </div>
        )}
      </div>

      {confirmExport && (
        <div
          role="group"
          aria-label="Confirm export"
          className="mb-2 flex flex-wrap items-center gap-2 rounded-card border border-border p-2 text-[12px]"
        >
          <span className="text-muted-foreground">
            Writes the plan to docs/plans in the ticket's workspace. It counts
            as a change to the code.
          </span>
          <button
            type="button"
            onClick={() => void doExport()}
            className={button}
          >
            Export
          </button>
          <button
            type="button"
            onClick={() => setConfirmExport(false)}
            className={button}
          >
            Cancel
          </button>
        </div>
      )}
      {exported && (
        <p className="mb-2 text-[12px] text-success">Exported to {exported}</p>
      )}
      {error && (
        <p
          role="alert"
          className="mb-2 flex items-center gap-1 text-[12px] text-danger"
        >
          <XCircle aria-hidden="true" className="size-3.5" /> {error}
        </p>
      )}

      {draft === null ? (
        <>
          <pre className="whitespace-pre-wrap break-words font-sans text-[13px]">
            {plan.markdown}
          </pre>
          {plan.acMapping.length > 0 && (
            <ul className="mt-2 flex flex-col gap-1 text-[12px]">
              {plan.acMapping.map((m) => (
                <li key={m.criterionId} className="flex gap-2">
                  <span className="w-11 shrink-0 font-mono text-muted-foreground">
                    {m.criterionId}
                  </span>
                  <span>{m.approach}</span>
                </li>
              ))}
            </ul>
          )}
        </>
      ) : (
        <div className="flex flex-col gap-2">
          <label htmlFor="plan-editor" className="sr-only">
            Plan text
          </label>
          <textarea
            id="plan-editor"
            value={draft}
            onChange={(e) => setDraft(e.target.value)}
            rows={12}
            className="w-full resize-y rounded-card border border-border bg-background px-2 py-1.5 font-mono text-[12px]"
          />
          <p className="text-[12px] text-muted-foreground">
            Saving creates plan v{plan.version + 1} and runs Plan Review on it.
          </p>
          <div className="flex gap-2">
            <button
              type="button"
              disabled={
                busy || !draft.trim() || draft.trim() === plan.markdown.trim()
              }
              onClick={() => void save()}
              className="inline-flex h-7 items-center rounded-card bg-primary px-2 text-[12px] font-semibold text-primary-foreground disabled:opacity-50"
            >
              Save and review
            </button>
            <button
              type="button"
              onClick={() => setDraft(null)}
              className={button}
            >
              Cancel
            </button>
          </div>
        </div>
      )}
    </section>
  );
}
