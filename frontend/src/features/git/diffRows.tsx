/** A path that keeps the file name visible: only the folder is cut off when there is no room. */
export function PathLabel({ path }: { path: string }) {
  const cut = path.replace(/\/+$/, '').lastIndexOf('/') + 1

  return (
    <span className="flex min-w-0">
      {cut > 0 && <span className="truncate text-muted-foreground">{path.slice(0, cut)}</span>}
      <span className="max-w-full shrink-0 truncate">{path.slice(cut)}</span>
    </span>
  )
}

/** "18 changes −48 +52", as in the header of an IDE's compare window. */
export function ChangeCounts({ changes, additions, deletions }: { changes?: number; additions: number; deletions: number }) {
  return (
    <span className="flex shrink-0 items-center gap-1.5 font-mono text-code tabular-nums">
      {changes !== undefined && (
        <span className="font-sans text-meta text-muted-foreground">
          {changes} {changes === 1 ? 'change' : 'changes'}
        </span>
      )}
      <span className="text-danger">−{deletions}</span>
      <span className="text-success">+{additions}</span>
    </span>
  )
}
