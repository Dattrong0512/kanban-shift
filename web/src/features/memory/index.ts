export { EmbeddingSettings } from './EmbeddingSettings'
export { MemoryView, type MemorySubTab, type MemoryViewProps } from './MemoryView'
export { type ResumeConversationRequest } from './ConversationsTab'
export {
  clearConversationIndex,
  getConversationDetail,
  getConversationIndexing,
  listMemoryPage,
  mutateMemory,
  searchConversations,
  setConversationIndexing,
  type ConversationDetail,
  type ConversationIndexingStatus,
  type ConversationMatch,
  type ConversationSearchResponse,
  type ConversationTicketGroup,
  type ConversationTurn,
  type MemoryEntry,
  type MemoryPage,
  type MemoryState,
} from './memoryApi'

/** Route descriptor exported for AppShell / IconRail / CommandPalette integration (PR3 + PR8). */
export const MEMORY_ROUTE = {
  id: 'memory',
  label: 'Memory',
  commandLabel: 'Go to Memory',
} as const
