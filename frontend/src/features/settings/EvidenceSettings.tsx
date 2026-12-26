import { useCallback, useEffect, useMemo, useState } from 'react'
import { AlertTriangle, HardDrive, RefreshCw, Trash2 } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button, Card, CardHeader, CardTitle } from '../../shared/ui'
import { OptionPicker } from '../../shared/ui/OptionPicker'
import { DeleteEvidenceDialog } from './DeleteEvidenceDialog'
import { EvidenceRules } from './EvidenceRules'
import { canDelete, EvidenceTable, resultOf, type SizeSort } from './EvidenceTable'
import { countOf, deleteEvidence, formatBytes, getEvidence, type EvidenceEntry, type EvidenceOverview } from './evidenceApi'

const FILTER_CLASS = 'h-9 cursor-pointer rounded-control border bg-card px-3.5 text-ui font-medium text-foreground hover:bg-muted'
const ALL = 'all'
const NONE = 'none'

/** Settings → Storage: the evidence files of all test and QA runs. */
export function EvidenceSettings() {
  const [overview, setOverview] = useState<EvidenceOverview | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [project, setProject] = useState(ALL)
  const [result, setResult] = useState(ALL)
  const [sort, setSort] = useState<SizeSort>('none')
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set())
  const [confirming, setConfirming] = useState<EvidenceEntry[] | null>(null)
  const [deleting, setDeleting] = useState(false)

  const load = useCallback(
    (signal?: AbortSignal) =>
      getEvidence(signal)
        .then((next) => {
          setOverview(next)
          setSelected((old) => new Set(next.entries.filter((e) => canDelete(e) && old.has(e.key)).map((e) => e.key)))
          setLoading(false)
        })
        .catch((e: unknown) => {
          if (!signal?.aborted) {
            setError(apiErrorMessage(e, 'Could not read the evidence folder.'))
            setLoading(false)
          }
        }),
    [],
  )

  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load])

  const entries = useMemo(() => overview?.entries ?? [], [overview])
  const projectOptions = useMemo(() => {
    const names = new Map<string, string>()

    for (const entry of entries) {
      names.set(entry.projectId ?? NONE, entry.projectId ? entry.projectName ?? 'Removed project' : 'No project')
    }

    return [{ id: ALL, label: 'All projects' }, ...[...names].map(([id, label]) => ({ id, label }))]
  }, [entries])
  const resultOptions = useMemo(() => {
    const names = new Map(entries.map((entry) => [entry.result ?? NONE, resultOf(entry).label]))
    return [{ id: ALL, label: 'All results' }, ...[...names].map(([id, label]) => ({ id, label }))]
  }, [entries])
  const shown = useMemo(() => {
    const list = entries.filter(
      (e) => (project === ALL || (e.projectId ?? NONE) === project) && (result === ALL || (e.result ?? NONE) === result),
    )

    if (sort !== 'none') {
      list.sort((a, b) => (sort === 'descending' ? b.sizeBytes - a.sizeBytes : a.sizeBytes - b.sizeBytes))
    }

    return list
  }, [entries, project, result, sort])
  // A filter hides rows; hidden rows are never deleted.
  const chosen = shown.filter((e) => selected.has(e.key))

  const select = (keys: string[], on: boolean) => {
    setSelected((old) => {
      const next = new Set(old)
      keys.forEach((key) => (on ? next.add(key) : next.delete(key)))
      return next
    })
  }

  const confirmDelete = async () => {
    if (!confirming) {
      return
    }

    setDeleting(true)
    setError(null)
    setNotice(null)

    try {
      const done = await deleteEvidence({
        keys: confirming.map((e) => e.key),
        files: totalFiles(confirming),
        sizeBytes: totalBytes(confirming),
      })
      setNotice(`Deleted ${countOf(done.deletedFiles, 'file')} (${formatBytes(done.deletedBytes)}).`)

      if (done.failures.length > 0) {
        const left = done.failures.reduce((sum, f) => sum + f.files, 0)
        setError(`${countOf(left, 'item')} could not be deleted. ${done.failures[0]!.reason}`)
      }
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not delete the evidence files.'))
    } finally {
      setDeleting(false)
      setConfirming(null)
      await load()
    }
  }

  const overLimit = overview !== null && overview.totalBytes > overview.settings.warnBytes

  return (
    <div className="flex flex-col gap-5">
      <Card as="section" aria-label="Evidence storage" padding="none">
        <CardHeader>
          <div className="flex min-w-0 flex-col gap-0.5">
            <span className="inline-flex items-center gap-2">
              <HardDrive aria-hidden="true" className="size-4 text-muted-foreground" />
              <CardTitle serif>Evidence</CardTitle>
            </span>
            <p className="text-ui text-muted-foreground">Screenshots, videos, traces and logs of test and QA runs.</p>
          </div>
          <Button
            variant="icon"
            aria-label="Refresh evidence"
            disabled={loading}
            onClick={() => {
              setError(null)
              setNotice(null)
              setLoading(true)
              void load()
            }}
          >
            <RefreshCw aria-hidden="true" className={`size-4 ${loading ? 'animate-spin motion-reduce:animate-none' : ''}`} />
          </Button>
        </CardHeader>

        <div className="flex flex-col gap-3 p-4">
          {overview && (
            <p className="text-ui font-semibold tabular-nums text-foreground">
              Total storage: {formatBytes(overview.totalBytes)} · {countOf(entries.length, 'run')} · {countOf(overview.totalFiles, 'file')}
            </p>
          )}
          {overview?.problem && (
            <p role="alert" className="flex items-start gap-2 text-ui text-danger">
              <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
              <span>{overview.problem}</span>
            </p>
          )}
          {overLimit && (
            <p role="status" className="flex items-start gap-2 text-ui text-foreground">
              <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
              <span>Evidence uses more than {formatBytes(overview.settings.warnBytes)}. Delete old runs, or keep only the latest ones.</span>
            </p>
          )}
          {error && (
            <p role="alert" className="flex items-start gap-2 text-ui text-danger">
              <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
              <span>{error}</span>
            </p>
          )}
          <p role="status" className={notice ? 'text-ui text-foreground' : 'sr-only'}>
            {notice}
          </p>

          {!overview && loading && <p className="text-ui text-muted-foreground">Counting evidence files…</p>}
          {overview && !overview.problem && entries.length === 0 && (
            <p className="text-ui text-muted-foreground">No evidence files yet. They appear here after a test or QA run.</p>
          )}

          {entries.length > 0 && (
            <>
              <div className="flex flex-wrap items-center gap-2">
                <OptionPicker id="evidence-project" name="Project" floating className={FILTER_CLASS} options={projectOptions} value={project} onChoose={setProject} />
                <OptionPicker id="evidence-result" name="Result" floating className={FILTER_CLASS} options={resultOptions} value={result} onChoose={setResult} />
                <Button className="ml-auto" disabled={chosen.length === 0 || deleting} onClick={() => setConfirming(chosen)}>
                  <Trash2 aria-hidden="true" className="size-4" />
                  {chosen.length === 0 ? 'Delete selected' : `Delete ${countOf(chosen.length, 'run')}`}
                </Button>
              </div>
              {shown.length === 0 ? (
                <p className="text-ui text-muted-foreground">No runs match these filters.</p>
              ) : (
                <EvidenceTable
                  entries={shown}
                  selected={selected}
                  onSelect={select}
                  sort={sort}
                  onSort={setSort}
                  onDelete={(entry) => setConfirming([entry])}
                />
              )}
            </>
          )}
        </div>
      </Card>

      {overview && !overview.problem && (
        <EvidenceRules key={`${overview.settings.warnBytes}:${overview.settings.keepRuns ?? ''}`} settings={overview.settings} onSaved={() => void load()} />
      )}

      {confirming && (
        <DeleteEvidenceDialog
          runs={confirming.length}
          files={totalFiles(confirming)}
          sizeBytes={totalBytes(confirming)}
          busy={deleting}
          onCancel={() => setConfirming(null)}
          onConfirm={() => void confirmDelete()}
        />
      )}
    </div>
  )
}

function totalFiles(entries: EvidenceEntry[]): number {
  return entries.reduce((sum, e) => sum + e.files, 0)
}

function totalBytes(entries: EvidenceEntry[]): number {
  return entries.reduce((sum, e) => sum + e.sizeBytes, 0)
}
