import { LoaderCircle } from 'lucide-react'

export function LoadingState({ label = 'Loading…', splash = false }: { label?: string; splash?: boolean }) {
  return (
    <div role="status" className={splash
      ? 'accent-surface grid h-full min-h-40 place-content-center justify-items-center gap-3 bg-background text-muted-foreground'
      : 'flex h-full min-h-16 flex-1 items-center justify-center gap-2 text-ui text-muted-foreground'}>
      {splash && (
        <>
          <img src={`${import.meta.env.BASE_URL}favicon.svg`} alt="" className="size-12" />
          <span className="text-heading font-semibold text-foreground">KanbanShift</span>
        </>
      )}
      <span className="inline-flex items-center gap-2 text-ui">
        <LoaderCircle aria-hidden="true" className="size-4 animate-spin text-brand-text motion-reduce:animate-none" />
        {label}
      </span>
    </div>
  )
}
