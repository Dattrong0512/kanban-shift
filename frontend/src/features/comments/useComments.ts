import { useCallback, useEffect, useMemo } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { createStore, useStore, type Store } from '../../lib/store'
import {
  createComment,
  deleteComment,
  listComments,
  sendComments,
  updateComment,
  type CommentState,
  type CreateCommentRequest,
  type ReviewComment,
  type SendCommentsResponse,
} from './commentsApi'

interface CommentsState {
  comments: ReviewComment[]
  loaded: boolean
  error: string | null
}

export interface UseCommentsResult {
  comments: ReviewComment[]
  loading: boolean
  error: string | null
  reload: () => Promise<void>
  add: (body: CreateCommentRequest) => Promise<ReviewComment>
  edit: (id: string, body: string) => Promise<void>
  setCommentState: (id: string, state: CommentState) => Promise<void>
  remove: (id: string) => Promise<void>
  send: (ids?: string[], note?: string) => Promise<SendCommentsResponse>
}

const EMPTY: CommentsState = { comments: [], loaded: false, error: null }
const NO_COMMENTS = createStore(EMPTY)

/** One list per ticket, so the diff, the Changes tab and the pull request always show the same comments. */
const stores = new Map<string, Store<CommentsState>>()
const lastRequest = new Map<string, number>()

function storeOf(ticketId: string): Store<CommentsState> {
  let store = stores.get(ticketId)

  if (!store) {
    store = createStore(EMPTY)
    stores.set(ticketId, store)
  }

  return store
}

const change = (ticketId: string, edit: (comments: ReviewComment[]) => ReviewComment[]) => {
  // What the user just did is newer than any list that is still on its way.
  lastRequest.set(ticketId, (lastRequest.get(ticketId) ?? 0) + 1)
  storeOf(ticketId).setState((prev) => ({ ...prev, comments: edit(prev.comments) }))
}

export async function reloadComments(ticketId: string): Promise<void> {
  const request = (lastRequest.get(ticketId) ?? 0) + 1
  lastRequest.set(ticketId, request)

  try {
    const { comments } = await listComments(ticketId)

    if (lastRequest.get(ticketId) === request) {
      storeOf(ticketId).setState(() => ({ comments, loaded: true, error: null }))
    }
  } catch (err: unknown) {
    if (lastRequest.get(ticketId) === request) {
      storeOf(ticketId).setState((prev) => ({ ...prev, loaded: true, error: apiErrorMessage(err, 'Could not load comments.') }))
    }
  }
}

/** Without a ticket there are no comments. */
export function useComments(ticketId: string | null): UseCommentsResult {
  const { comments, loaded, error } = useStore(ticketId ? storeOf(ticketId) : NO_COMMENTS, (state) => state)

  const reload = useCallback(() => (ticketId ? reloadComments(ticketId) : Promise.resolve()), [ticketId])

  useEffect(() => {
    void reload()
  }, [reload])

  const actions = useMemo(() => {
    const replace = (updated: ReviewComment) =>
      change(ticketId!, (all) => all.map((comment) => (comment.id === updated.id ? updated : comment)))

    return {
      add: async (body: CreateCommentRequest) => {
        const created = await createComment(ticketId!, body)
        change(ticketId!, (all) => [...all, created])
        return created
      },
      edit: async (id: string, body: string) => replace(await updateComment(ticketId!, id, { body })),
      setCommentState: async (id: string, state: CommentState) => replace(await updateComment(ticketId!, id, { state })),
      remove: async (id: string) => {
        await deleteComment(ticketId!, id)
        change(ticketId!, (all) => all.filter((comment) => comment.id !== id))
      },
      send: async (ids?: string[], note?: string) => {
        const result = await sendComments(ticketId!, { ids, note })
        await reloadComments(ticketId!)
        return result
      },
    }
  }, [ticketId])

  return { comments, loading: ticketId !== null && !loaded, error, reload, ...actions }
}

/** For test isolation. */
export function resetComments(): void {
  stores.clear()
  lastRequest.clear()
}
