import { useEffect, useId, useMemo, useState } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  ChevronDown,
  ChevronUp,
  FilePlus2,
  GitBranch,
  Plug,
  RefreshCw,
  Shield,
  ShieldCheck,
  XCircle,
} from 'lucide-react'
import { Button, Chip } from '../../../components'
import { ApiError, apiErrorMessage } from '../../../lib/api'
import {
  fetchRepositorySuggestions,
  formatProviderScope,
  formatStepScope,
  isPlainObject,
  trustRepositorySuggestion,
  type ManifestSuggestionCategory,
  type ManifestSuggestionItem,
  type RepositorySuggestionsResponse,
} from './automationApi'
import { ManifestDiffView } from './manifestDiff'

export interface RepositorySuggestionsSectionProps {
  projectId: string
  categories: readonly ManifestSuggestionCategory[]
  refreshKey?: number
  onTrusted?: (category: ManifestSuggestionCategory) => void | Promise<void>
}

interface SuggestionsState {
  key: string
  data: RepositorySuggestionsResponse | null
  error: string | null
}

function formatSuggestionContent(category: ManifestSuggestionCategory, value: unknown): string | null {
  if (value === null || value === undefined) {
    return null
  }

  if (category === 'skills' && isPlainObject(value) && typeof value.rawMarkdown === 'string') {
    return value.rawMarkdown
  }

  if (typeof value === 'string') {
    return value
  }

  return JSON.stringify(value, null, 2)
}

function suggestionKey(item: ManifestSuggestionItem): string {
  return `${item.category}:${item.name}:${item.sourcePath}`
}

function statusChipProps(item: ManifestSuggestionItem) {
  if (item.validationError) {
    return { label: 'Invalid', tone: 'danger' as const, icon: XCircle }
  }

  if (item.status === 'matching') {
    return { label: 'Trusted', tone: 'success' as const, icon: ShieldCheck }
  }

  if (item.status === 'changed') {
    return { label: 'Changed', tone: 'warning' as const, icon: AlertTriangle }
  }

  return { label: 'New', tone: 'warning' as const, icon: FilePlus2 }
}

function formatSuggestionScopeSummary(item: ManifestSuggestionItem): string | null {
  if (!isPlainObject(item.content)) {
    return null
  }

  if (item.category === 'skills') {
    const steps = item.content.steps as readonly string[] | string | undefined
    const providers = item.content.providers as readonly string[] | string | undefined
    return `Step: ${formatStepScope(steps)} · Provider: ${formatProviderScope(providers)}`
  }

  if (item.category === 'hooks') {
    const eventName = typeof item.content.event === 'string' ? item.content.event : ''
    const step = item.content.step as readonly string[] | string | undefined
    return eventName ? `Event: ${eventName} · Step: ${formatStepScope(step)}` : `Step: ${formatStepScope(step)}`
  }

  return null
}

function categoryChipProps(category: ManifestSuggestionCategory) {
  if (category === 'mcp') {
    return { label: 'MCP tool', icon: Plug }
  }

  if (category === 'permissions') {
    return { label: 'Permission rule', icon: Shield }
  }

  return null
}

/**
 * Dedicated Warm Paper "From repository" review section rendered inside Skills, Hooks,
 * Tools & permissions, and Verification tabs. Manifests read from `.kanbanshift/` never
 * execute until the user explicitly reviews the content/diff and clicks "Trust and enable".
 */
export function RepositorySuggestionsSection({
  projectId,
  categories,
  refreshKey = 0,
  onTrusted,
}: RepositorySuggestionsSectionProps) {
  const baseId = useId()
  const [localRefresh, setLocalRefresh] = useState(0)
  const [state, setState] = useState<SuggestionsState>({ key: '', data: null, error: null })
  const [expanded, setExpanded] = useState<Record<string, boolean>>({})
  const [trustingKey, setTrustingKey] = useState<string | null>(null)
  const [alertMessage, setAlertMessage] = useState<string | null>(null)
  const [statusMessage, setStatusMessage] = useState<string | null>(null)

  const requestKey = `${projectId}:${refreshKey}:${localRefresh}`
  const loading = state.key !== requestKey

  useEffect(() => {
    const controller = new AbortController()
    let active = true

    fetchRepositorySuggestions(projectId, controller.signal)
      .then((next) => {
        if (!active || controller.signal.aborted) {
          return
        }

        setState({ key: requestKey, data: next, error: null })
      })
      .catch((err: unknown) => {
        if (!active || controller.signal.aborted) {
          return
        }

        if (err instanceof DOMException && err.name === 'AbortError') {
          return
        }

        if (err instanceof ApiError && err.status === 404) {
          setState({ key: requestKey, data: null, error: null })
          return
        }

        setState({
          key: requestKey,
          data: null,
          error: apiErrorMessage(err, 'Could not load repository suggestions.'),
        })
      })

    return () => {
      active = false
      controller.abort()
    }
  }, [projectId, requestKey])

  const items = useMemo(() => {
    if (!state.data) {
      return []
    }

    const collected: ManifestSuggestionItem[] = []

    for (const category of categories) {
      const list = state.data[category]

      if (Array.isArray(list)) {
        collected.push(...list)
      }
    }

    return collected
  }, [state.data, categories])

  const showCategoryBadge = categories.length > 1
  const manifestRoot = state.data?.manifestRoot || '.kanbanshift'

  const toggleExpanded = (key: string) => {
    setExpanded((prev) => ({ ...prev, [key]: !prev[key] }))
  }

  const handleRefresh = () => {
    setAlertMessage(null)
    setStatusMessage(null)
    setLocalRefresh((value) => value + 1)
  }

  const handleTrust = async (item: ManifestSuggestionItem) => {
    const key = suggestionKey(item)

    if (trustingKey !== null || item.validationError || item.status === 'matching' || !item.sourceHash) {
      return
    }

    setTrustingKey(key)
    setAlertMessage(null)
    setStatusMessage(null)

    try {
      await trustRepositorySuggestion(projectId, {
        category: item.category,
        name: item.name,
        sourceHash: item.sourceHash,
      })
      setStatusMessage(`Trusted and enabled ${item.name}.`)
      setLocalRefresh((value) => value + 1)

      if (onTrusted) {
        await onTrusted(item.category)
      }
    } catch (err) {
      if (err instanceof ApiError && (err.status === 409 || err.code === 'source_changed')) {
        setAlertMessage(
          err.message ||
            'The repository manifest changed while you were reviewing it. Refresh and review the latest version before trusting.',
        )
        setLocalRefresh((value) => value + 1)
      } else {
        setAlertMessage(apiErrorMessage(err, `Could not trust ${item.name}.`))
      }
    } finally {
      setTrustingKey(null)
    }
  }

  if (items.length === 0 && !state.error) {
    return null
  }

  return (
    <section
      aria-label="From repository"
      className="flex flex-col gap-3 rounded-card border border-border bg-surface p-3.5 text-[13px]"
    >
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-col gap-0.5">
          <h3 className="flex items-center gap-2 text-[14px] font-semibold text-foreground">
            <GitBranch aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
            <span>From repository</span>
          </h3>
          <p className="text-[13px] text-muted-foreground">
            Suggestions from <code className="font-mono text-[12.5px] text-foreground">{manifestRoot}/</code> never run until you review and trust them.
          </p>
        </div>

        <Button
          variant="icon"
          aria-label="Refresh repository suggestions"
          title="Refresh repository suggestions"
          disabled={loading || trustingKey !== null}
          onClick={handleRefresh}
        >
          <RefreshCw aria-hidden="true" className={loading ? 'size-4 animate-spin motion-reduce:animate-none' : 'size-4'} />
        </Button>
      </div>

      {(state.error || alertMessage) && (
        <p role="alert" className="flex items-start gap-1.5 text-[13px] text-danger">
          <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
          <span>{alertMessage ?? state.error}</span>
        </p>
      )}

      {statusMessage && (
        <p role="status" className="flex items-center gap-1.5 text-[13px] text-muted-foreground">
          <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
          <span>{statusMessage}</span>
        </p>
      )}

      {items.length > 0 && (
        <div className="flex flex-col gap-2.5">
          {items.map((item, index) => {
            const key = suggestionKey(item)
            const isExpanded = Boolean(expanded[key])
            const panelId = `${baseId}-suggestion-${index}`
            const badge = statusChipProps(item)
            const categoryBadge = showCategoryBadge ? categoryChipProps(item.category) : null
            const proposedText = formatSuggestionContent(item.category, item.content)
            const currentText = formatSuggestionContent(item.category, item.currentContent)
            const scopeSummary = formatSuggestionScopeSummary(item)
            const isMatching = !item.validationError && item.status === 'matching'
            const isTrusting = trustingKey === key

            return (
              <article
                key={key}
                aria-label={`${item.name} (${item.sourcePath})`}
                className="flex flex-col gap-2.5 rounded-card border border-border bg-card p-3"
              >
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex min-w-0 flex-wrap items-center gap-2">
                    <span className="text-[14px] font-semibold text-foreground">{item.name}</span>
                    {categoryBadge && (
                      <Chip tone="neutral" icon={categoryBadge.icon}>
                        {categoryBadge.label}
                      </Chip>
                    )}
                    <Chip tone={badge.tone} icon={badge.icon}>
                      {badge.label}
                    </Chip>
                    <span className="truncate font-mono text-[12.5px] text-muted-foreground" title={item.sourcePath}>
                      {item.sourcePath}
                    </span>
                  </div>

                  <Button
                    variant="secondary"
                    aria-expanded={isExpanded}
                    aria-controls={panelId}
                    onClick={() => toggleExpanded(key)}
                  >
                    {isExpanded ? (
                      <ChevronUp aria-hidden="true" className="size-4" />
                    ) : (
                      <ChevronDown aria-hidden="true" className="size-4" />
                    )}
                    Review
                  </Button>
                </div>

                {scopeSummary && <p className="text-[13px] text-muted-foreground">{scopeSummary}</p>}

                {item.validationError && (
                  <p role="alert" className="flex items-start gap-1.5 text-[13px] text-danger">
                    <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                    <span>{item.validationError}</span>
                  </p>
                )}

                {isExpanded && (
                  <div id={panelId} className="flex flex-col gap-3 border-t border-border pt-3">
                    {item.sourceHash && (
                      <p className="break-all font-mono text-[12px] text-muted-foreground">Repository SHA-256 {item.sourceHash}</p>
                    )}

                    {currentText !== null && proposedText !== null && item.status === 'changed' && (
                      <div className="flex flex-col gap-1.5">
                        <p className="text-[13px] font-semibold text-muted-foreground">Diff against current configuration</p>
                        <ManifestDiffView currentText={currentText} proposedText={proposedText} label={`Diff for ${item.name}`} />
                      </div>
                    )}

                    {isMatching && (
                      <p className="text-[13px] text-muted-foreground">Matches your currently trusted configuration.</p>
                    )}

                    <div className="flex flex-col gap-1.5">
                      <p className="text-[13px] font-semibold text-muted-foreground">Proposed manifest</p>
                      {proposedText !== null ? (
                        <pre
                          aria-label={`Proposed manifest for ${item.name}`}
                          className="max-h-60 overflow-auto whitespace-pre-wrap break-words rounded-input border border-border bg-surface p-3 font-mono text-[12.5px] text-foreground"
                        >
                          {proposedText}
                        </pre>
                      ) : (
                        <p className="text-[13px] text-muted-foreground">
                          Manifest content could not be parsed. Fix the validation error in the repository file and refresh.
                        </p>
                      )}
                    </div>

                    <div className="flex flex-wrap items-center gap-2">
                      {isMatching ? (
                        <Button variant="primary" disabled>
                          <ShieldCheck aria-hidden="true" className="size-4" />
                          Trusted
                        </Button>
                      ) : (
                        <Button
                          variant="primary"
                          disabled={trustingKey !== null || Boolean(item.validationError) || !item.sourceHash}
                          onClick={() => void handleTrust(item)}
                        >
                          <ShieldCheck aria-hidden="true" className="size-4" />
                          {isTrusting ? 'Trusting…' : 'Trust and enable'}
                        </Button>
                      )}
                    </div>
                  </div>
                )}
              </article>
            )
          })}
        </div>
      )}
    </section>
  )
}
