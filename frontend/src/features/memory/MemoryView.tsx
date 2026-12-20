import { useCallback, useEffect, useState } from 'react'
import { FolderGit2, Plus, Search } from 'lucide-react'
import { Button, Card, Chip, FIELD_INPUT_CLASS } from '../../components'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { ConversationsTab, type ResumeConversationRequest } from './ConversationsTab'
import { KnowledgeTab } from './KnowledgeTab'

export type MemorySubTab = 'knowledge' | 'conversations'

export interface MemoryViewProps {
  project: Project | null
  realtime?: Realtime | null
  initialTab?: MemorySubTab
  onOpenTicket?: (ticketId: string) => void
  onResumeInTerminal?: (request: ResumeConversationRequest) => Promise<boolean | void> | void
  onPendingCountChange?: (count: number) => void
  onAddProject?: () => void
}

const REFRESH_EVENTS = ['LearningProposed', 'SessionChanged', 'TerminalChanged'] as const

export function MemoryView({
  project,
  realtime = null,
  initialTab = 'knowledge',
  onOpenTicket,
  onResumeInTerminal,
  onPendingCountChange,
  onAddProject,
}: MemoryViewProps) {
  const [activeTab, setActiveTab] = useState<MemorySubTab>(initialTab)
  const [searchInput, setSearchInput] = useState('')
  const [debouncedQuery, setDebouncedQuery] = useState('')
  const [knowledgeTotal, setKnowledgeTotal] = useState<number>(0)
  const [refreshKey, setRefreshKey] = useState(0)

  useEffect(() => {
    const timer = setTimeout(() => {
      setDebouncedQuery(searchInput)
    }, 150)

    return () => {
      clearTimeout(timer)
    }
  }, [searchInput])

  useRealtimeEvents(
    realtime,
    REFRESH_EVENTS,
    project?.id ?? null,
    useCallback(() => {
      setRefreshKey((k) => k + 1)
    }, []),
  )

  const handleCountsChange = useCallback(
    (counts: { pending: number; verified: number; archived: number }) => {
      setKnowledgeTotal(counts.pending + counts.verified)
      onPendingCountChange?.(counts.pending)
    },
    [onPendingCountChange],
  )

  if (!project) {
    return (
      <div className="h-full overflow-y-auto">
        <div className="mx-auto flex w-full max-w-[1160px] flex-col gap-4 p-6">
          <h1 className="font-serif text-[24px] font-medium leading-tight text-foreground">Memory</h1>
          <Card as="section" aria-label="No project selected" padding="md">
            <div className="flex flex-col items-start gap-3 py-2">
              <h2 className="font-serif text-[20px] font-medium text-foreground">No project selected</h2>
              <p className="text-[14px] text-muted-foreground">
                Add or select a local Git repository to browse project knowledge and redacted conversations.
              </p>
              {onAddProject && (
                <Button variant="primary" onClick={onAddProject}>
                  <Plus aria-hidden="true" className="size-4" />
                  Add project
                </Button>
              )}
            </div>
          </Card>
        </div>
      </div>
    )
  }

  return (
    <div className="h-full overflow-y-auto">
      <div className="mx-auto flex w-full max-w-[1280px] flex-col gap-5 p-6">
      <header className="flex flex-wrap items-center justify-between gap-4">
        <h1 className="font-serif text-[24px] font-medium leading-tight text-foreground">Memory</h1>
        <div className="relative flex min-w-[260px] flex-1 max-w-[460px] items-center">
          <Search aria-hidden="true" className="pointer-events-none absolute left-3 size-4 text-muted-foreground" />
          <input
            type="search"
            aria-label="Search memory and conversations"
            className={`${FIELD_INPUT_CLASS} w-full rounded-pill pl-9`}
            placeholder="Search memory and conversations…"
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
          />
        </div>
      </header>

      <div className="flex flex-wrap items-center justify-between gap-3 border-b border-border pb-2">
        <div role="tablist" aria-label="Memory sections" className="flex items-center gap-4">
          <button
            type="button"
            role="tab"
            aria-selected={activeTab === 'knowledge'}
            onClick={() => setActiveTab('knowledge')}
            className={`border-b-2 pb-2 text-[14px] font-medium transition-colors ${
              activeTab === 'knowledge'
                ? 'border-primary text-foreground'
                : 'border-transparent text-muted-foreground hover:text-foreground'
            }`}
          >
            Knowledge ({knowledgeTotal})
          </button>
          <button
            type="button"
            role="tab"
            aria-selected={activeTab === 'conversations'}
            onClick={() => setActiveTab('conversations')}
            className={`border-b-2 pb-2 text-[14px] font-medium transition-colors ${
              activeTab === 'conversations'
                ? 'border-primary text-foreground'
                : 'border-transparent text-muted-foreground hover:text-foreground'
            }`}
          >
            Conversations
          </button>
        </div>

        <div className="flex items-center gap-2 text-[13px] text-muted-foreground">
          <span>Project:</span>
          <Chip icon={FolderGit2}>{project.name}</Chip>
        </div>
      </div>

      {activeTab === 'knowledge' ? (
        <KnowledgeTab
          key={project.id}
          projectId={project.id}
          query={debouncedQuery}
          refreshKey={refreshKey}
          onOpenTicket={onOpenTicket}
          onCountsChange={handleCountsChange}
        />
      ) : (
        <ConversationsTab
          key={project.id}
          projectId={project.id}
          query={debouncedQuery}
          refreshKey={refreshKey}
          onOpenTicket={onOpenTicket}
          onResumeInTerminal={onResumeInTerminal}
          onMemorySaved={() => setRefreshKey((k) => k + 1)}
        />
      )}
      </div>
    </div>
  )
}
