import { useCallback } from 'react'
import { apiErrorMessage } from '../../../lib/api'
import { createStore, useStore } from '../../../lib/store'
import {
  decideLeadProposal,
  getLeadChat,
  isLeadChatDto,
  retryLeadChatMessage,
  sendLeadChatMessage,
  type LeadChatDto,
  type LeadProposalAction,
  type LeadProposalDto,
} from './leadChatApi'

const DRAFT_STORAGE_KEY = 'kanbanshift.leadChatDrafts.v1'
const MAX_SAVED_DRAFTS = 100

interface PendingRequest {
  text: string
  requestId: string
}

export interface LeadChatTicketState {
  snapshot: LeadChatDto | null
  draft: string
  loading: boolean
  sending: boolean
  retryingId: string | null
  decidingProposalId: string | null
  error: string | null
  proposalError: string | null
  pendingRequest: PendingRequest | null
}

interface LeadChatStoreState {
  drafts: Record<string, string>
  byTicket: Record<string, Omit<LeadChatTicketState, 'draft'>>
}

const EMPTY_TICKET_SLICE: Omit<LeadChatTicketState, 'draft'> = Object.freeze({
  snapshot: null,
  loading: false,
  sending: false,
  retryingId: null,
  decidingProposalId: null,
  error: null,
  proposalError: null,
  pendingRequest: null,
})

const EMPTY_TICKET_STATE: LeadChatTicketState = Object.freeze({
  ...EMPTY_TICKET_SLICE,
  draft: '',
})

function readSavedDrafts(): Record<string, string> {
  try {
    const raw = localStorage.getItem(DRAFT_STORAGE_KEY)

    if (!raw) {
      return {}
    }

    const parsed = JSON.parse(raw) as unknown

    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
      return {}
    }

    const drafts: Record<string, string> = {}

    for (const [ticketId, value] of Object.entries(parsed)) {
      if (typeof value === 'string' && value.length > 0) {
        drafts[ticketId] = value
      }
    }

    return drafts
  } catch {
    return {}
  }
}

function writeSavedDrafts(drafts: Record<string, string>): void {
  try {
    const entries = Object.entries(drafts).filter(([, text]) => text.length > 0).slice(-MAX_SAVED_DRAFTS)

    if (entries.length === 0) {
      localStorage.removeItem(DRAFT_STORAGE_KEY)
      return
    }

    localStorage.setItem(DRAFT_STORAGE_KEY, JSON.stringify(Object.fromEntries(entries)))
  } catch {
    // Storage unavailable.
  }
}

function makeRequestId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID()
  }

  return `lead-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`
}

const leadChatStore = createStore<LeadChatStoreState>({
  drafts: readSavedDrafts(),
  byTicket: {},
})

const latestLoadSeq = new Map<string, number>()

function bumpSeq(ticketId: string): number {
  const seq = (latestLoadSeq.get(ticketId) ?? 0) + 1
  latestLoadSeq.set(ticketId, seq)
  return seq
}

function patchTicketSlice(
  ticketId: string,
  updater: (prev: Omit<LeadChatTicketState, 'draft'>) => Omit<LeadChatTicketState, 'draft'>,
): void {
  leadChatStore.setState((state) => {
    const prevSlice = state.byTicket[ticketId] ?? EMPTY_TICKET_SLICE
    const nextSlice = updater(prevSlice)

    if (nextSlice === prevSlice) {
      return state
    }

    return {
      ...state,
      byTicket: {
        ...state.byTicket,
        [ticketId]: nextSlice,
      },
    }
  })
}

export function getLeadChatTicketState(ticketId: string | null): LeadChatTicketState {
  if (!ticketId) {
    return EMPTY_TICKET_STATE
  }

  const state = leadChatStore.getState()
  const slice = state.byTicket[ticketId] ?? EMPTY_TICKET_SLICE
  const draft = state.drafts[ticketId] ?? ''
  return { ...slice, draft }
}

export function useLeadChatTicketState(ticketId: string): LeadChatTicketState {
  const select = useCallback(
    (state: LeadChatStoreState): LeadChatTicketState => {
      const slice = state.byTicket[ticketId] ?? EMPTY_TICKET_SLICE
      const draft = state.drafts[ticketId] ?? ''
      return { ...slice, draft }
    },
    [ticketId],
  )
  return useStore(leadChatStore, select)
}

export function setLeadChatDraft(ticketId: string, text: string): void {
  leadChatStore.setState((state) => {
    const nextDrafts = { ...state.drafts }

    if (text.length === 0) {
      delete nextDrafts[ticketId]
    } else {
      delete nextDrafts[ticketId]
      nextDrafts[ticketId] = text
    }

    writeSavedDrafts(nextDrafts)

    const prevSlice = state.byTicket[ticketId] ?? EMPTY_TICKET_SLICE
    const keepPending = prevSlice.pendingRequest && prevSlice.pendingRequest.text === text.trim()
    const nextSlice =
      prevSlice.pendingRequest && !keepPending ? { ...prevSlice, pendingRequest: null } : prevSlice

    return {
      drafts: nextDrafts,
      byTicket:
        nextSlice === prevSlice
          ? state.byTicket
          : {
              ...state.byTicket,
              [ticketId]: nextSlice,
            },
    }
  })
}

export async function loadLeadChat(ticketId: string): Promise<LeadChatDto | null> {
  const seq = bumpSeq(ticketId)

  patchTicketSlice(ticketId, (prev) => ({
    ...prev,
    loading: prev.snapshot === null,
    error: null,
  }))

  try {
    const snapshot = await getLeadChat(ticketId)

    if (latestLoadSeq.get(ticketId) !== seq) {
      return null
    }

    if (!isLeadChatDto(snapshot, ticketId)) {
      patchTicketSlice(ticketId, (prev) => ({
        ...prev,
        loading: false,
        error: 'Received an unexpected Lead chat response for this ticket.',
      }))
      return null
    }

    patchTicketSlice(ticketId, (prev) => ({
      ...prev,
      snapshot,
      loading: false,
      error: null,
    }))
    return snapshot
  } catch (error: unknown) {
    if (latestLoadSeq.get(ticketId) !== seq) {
      return null
    }

    patchTicketSlice(ticketId, (prev) => ({
      ...prev,
      loading: false,
      error: apiErrorMessage(error, 'Could not load the Lead chat.'),
    }))
    return null
  }
}

export async function submitLeadChatMessage(ticketId: string, rawText: string): Promise<boolean> {
  const text = rawText.trim()

  if (!text) {
    return false
  }

  const current = getLeadChatTicketState(ticketId)

  if (current.sending) {
    return false
  }

  // Reuse the same requestId when retrying the exact same draft after a lost response.
  const requestId =
    current.pendingRequest && current.pendingRequest.text === text
      ? current.pendingRequest.requestId
      : makeRequestId()

  patchTicketSlice(ticketId, (prev) => ({
    ...prev,
    sending: true,
    error: null,
    pendingRequest: { text, requestId },
  }))

  try {
    const snapshot = await sendLeadChatMessage(ticketId, text, requestId)
    bumpSeq(ticketId)
    leadChatStore.setState((state) => {
      const nextDrafts = { ...state.drafts }

      if ((nextDrafts[ticketId] ?? '').trim() === text) {
        delete nextDrafts[ticketId]
        writeSavedDrafts(nextDrafts)
      }

      const prevSlice = state.byTicket[ticketId] ?? EMPTY_TICKET_SLICE
      return {
        drafts: nextDrafts,
        byTicket: {
          ...state.byTicket,
          [ticketId]: {
            ...prevSlice,
            snapshot,
            loading: false,
            sending: false,
            error: null,
            pendingRequest: null,
          },
        },
      }
    })
    return true
  } catch (error: unknown) {
    patchTicketSlice(ticketId, (prev) => ({
      ...prev,
      sending: false,
      error: apiErrorMessage(error, 'Could not send the message to the Lead.'),
    }))
    return false
  }
}

export async function retryLeadChatMessageById(ticketId: string, messageId: string): Promise<boolean> {
  const current = getLeadChatTicketState(ticketId)

  if (current.retryingId !== null) {
    return false
  }

  patchTicketSlice(ticketId, (prev) => ({
    ...prev,
    retryingId: messageId,
    error: null,
  }))

  try {
    const snapshot = await retryLeadChatMessage(ticketId, messageId)
    bumpSeq(ticketId)
    patchTicketSlice(ticketId, (prev) => ({
      ...prev,
      snapshot,
      retryingId: null,
      error: null,
    }))
    return true
  } catch (error: unknown) {
    patchTicketSlice(ticketId, (prev) => ({
      ...prev,
      retryingId: null,
      error: apiErrorMessage(error, 'Could not ask the Lead again.'),
    }))
    return false
  }
}

export function isProposalBasisValid(
  proposal: LeadProposalDto,
  projectId: string,
  ticketId: string,
): boolean {
  if (!proposal.basis || typeof proposal.basis.projectId !== 'string') {
    return false
  }

  if (proposal.basis.projectId !== projectId) {
    return false
  }

  const hasBasisTicketId = typeof proposal.basis.ticketId === 'string' && proposal.basis.ticketId.trim().length > 0
  const hasProposalTicketId = typeof proposal.ticketId === 'string' && proposal.ticketId.trim().length > 0

  if (!hasBasisTicketId && !hasProposalTicketId) {
    return false
  }

  if (hasBasisTicketId && proposal.basis.ticketId !== ticketId) {
    return false
  }

  if (hasProposalTicketId && proposal.ticketId !== ticketId) {
    return false
  }

  return typeof proposal.contentHash === 'string' && proposal.contentHash.trim().length > 0
}

export async function decideLeadChatProposal(
  ticketId: string,
  proposalId: string,
  action: LeadProposalAction,
  contentHash: string,
  projectId: string,
): Promise<boolean> {
  const current = getLeadChatTicketState(ticketId)

  if (current.decidingProposalId !== null) {
    return false
  }

  const trimmedHash = contentHash.trim()
  const proposal = current.snapshot?.proposals?.find((item) => item.id === proposalId) ?? null

  if (!proposal || !trimmedHash || proposal.contentHash !== trimmedHash || !isProposalBasisValid(proposal, projectId, ticketId)) {
    patchTicketSlice(ticketId, (prev) => ({
      ...prev,
      proposalError: 'This proposal is unavailable or out of date. Refresh and ask the Lead to review again.',
    }))
    return false
  }

  const canDecide =
    (action === 'approve' || action === 'reject')
      ? proposal.state === 'pending'
      : proposal.state === 'failed' || (proposal.state === 'approved' && Boolean(proposal.problem))

  if (!canDecide) {
    patchTicketSlice(ticketId, (prev) => ({
      ...prev,
      proposalError: 'This action is no longer valid for the current proposal state.',
    }))
    return false
  }

  patchTicketSlice(ticketId, (prev) => ({
    ...prev,
    decidingProposalId: proposalId,
    proposalError: null,
  }))

  try {
    const response = await decideLeadProposal(ticketId, proposalId, action, trimmedHash)
    bumpSeq(ticketId)

    if (isLeadChatDto(response, ticketId)) {
      patchTicketSlice(ticketId, (prev) => ({
        ...prev,
        snapshot: response,
        decidingProposalId: null,
        proposalError: null,
      }))
      return true
    }

    patchTicketSlice(ticketId, (prev) => ({
      ...prev,
      decidingProposalId: null,
      proposalError: null,
    }))
    await loadLeadChat(ticketId)
    return true
  } catch (error: unknown) {
    const rawError = apiErrorMessage(error, 'Could not update this proposal.').trim()
    patchTicketSlice(ticketId, (prev) => ({
      ...prev,
      decidingProposalId: null,
      proposalError: rawError || 'Could not update this proposal.',
    }))
    // Re-read authoritative host state after a rejection/conflict without retrying the mutation.
    await loadLeadChat(ticketId)
    return false
  }
}

export function resetLeadChatStoreForTests(): void {
  latestLoadSeq.clear()
  try {
    localStorage.removeItem(DRAFT_STORAGE_KEY)
  } catch {
    // Ignore storage failures in test teardown.
  }

  leadChatStore.setState({
    drafts: {},
    byTicket: {},
  })
}
