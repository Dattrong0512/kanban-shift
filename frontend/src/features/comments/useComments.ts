import { useCallback, useEffect, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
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

export interface UseCommentsResult {
  comments: ReviewComment[]
  loading: boolean
  error: string | null
  reload: () => Promise<void>
  add: (body: CreateCommentRequest) => Promise<ReviewComment>
  edit: (id: string, body: string) => Promise<ReviewComment>
  setCommentState: (id: string, state: CommentState) => Promise<ReviewComment>
  remove: (id: string) => Promise<void>
  send: (ids?: string[], note?: string) => Promise<SendCommentsResponse>
}

export function useComments(ticketId: string): UseCommentsResult {
  const [comments, setComments] = useState<ReviewComment[]>([])
  const [resolvedTicketId, setResolvedTicketId] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)

  const reload = useCallback(async () => {
    try {
      const response = await listComments(ticketId)
      setComments(response.comments)
      setError(null)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not load comments.'))
    } finally {
      setResolvedTicketId(ticketId)
    }
  }, [ticketId])

  useEffect(() => {
    const controller = new AbortController()

    void listComments(ticketId, controller.signal)
      .then((response) => {
        if (!controller.signal.aborted) {
          setComments(response.comments)
          setError(null)
          setResolvedTicketId(ticketId)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load comments.'))
          setResolvedTicketId(ticketId)
        }
      })

    return () => controller.abort()
  }, [ticketId])

  const add = useCallback(
    async (body: CreateCommentRequest) => {
      const created = await createComment(ticketId, body)
      setComments((prev) => [...prev, created])
      return created
    },
    [ticketId],
  )

  const edit = useCallback(
    async (id: string, body: string) => {
      const updated = await updateComment(ticketId, id, { body })
      setComments((prev) => prev.map((c) => (c.id === id ? updated : c)))
      return updated
    },
    [ticketId],
  )

  const setCommentState = useCallback(
    async (id: string, state: CommentState) => {
      const updated = await updateComment(ticketId, id, { state })
      setComments((prev) => prev.map((c) => (c.id === id ? updated : c)))
      return updated
    },
    [ticketId],
  )

  const remove = useCallback(
    async (id: string) => {
      await deleteComment(ticketId, id)
      setComments((prev) => prev.filter((c) => c.id !== id))
    },
    [ticketId],
  )

  const send = useCallback(
    async (ids?: string[], note?: string) => {
      const result = await sendComments(ticketId, { ids, note })
      await reload()
      return result
    },
    [reload, ticketId],
  )

  return {
    comments,
    loading: resolvedTicketId !== ticketId,
    error,
    reload,
    add,
    edit,
    setCommentState,
    remove,
    send,
  }
}
