import { useCallback, useEffect, useRef } from 'react'
import { desktop } from '../../lib/desktop'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { getNeedsYou, type NeedsYouItem } from './feedApi'

export interface TicketPlace {
  projectId: string
  ticketId: string
}

const MAX_NOTES = 3
/** Notes know only their ticket, so remember its project. */
const projectOf = new Map<string, string>()

/** In a browser the user has to allow notifications. KanbanShift Desktop needs no question. */
export const notificationState = (): NotificationPermission | 'unsupported' =>
  desktop() ? 'granted' : 'Notification' in window ? Notification.permission : 'unsupported'

function showNote(projectId: string, item: NeedsYouItem, onOpen: (place: TicketPlace) => void): void {
  const title = `${item.ticketKey} needs you`
  const app = desktop()

  if (app) {
    projectOf.set(item.ticketId, projectId)
    app.notify({ title, body: item.text, ticketId: item.ticketId })
    return
  }

  if (notificationState() === 'granted') {
    const note = new Notification(title, { body: item.text, tag: item.id })
    note.onclick = () => {
      window.focus()
      onOpen({ projectId, ticketId: item.ticketId })
      note.close()
    }
  }
}

/** Tells the user about new "Needs you" items of a project while another window is in front. */
export function NeedsYouNotifier({
  projectId,
  realtime,
  onOpen,
}: {
  projectId: string
  realtime: Realtime | null
  onOpen: (place: TicketPlace) => void
}) {
  const known = useRef<Set<string> | null>(null)

  const refresh = useCallback(() => {
    getNeedsYou(projectId).then(
      (answer) => {
        const items = answer.items ?? []
        const before = known.current
        known.current = new Set(items.map((item) => item.id))

        // What already waited when the page opened is on the badge.
        if (before && !document.hasFocus()) {
          items
            .filter((item) => !before.has(item.id))
            .slice(-MAX_NOTES)
            .forEach((item) => showNote(projectId, item, onOpen))
        }
      },
      () => undefined,
    )
  }, [projectId, onOpen])

  useEffect(refresh, [refresh])
  useRealtimeEvents(realtime, ['needsYouChanged'], projectId, refresh)

  return null
}

/** Opens the ticket of a Desktop note that the user clicked. */
export function useOpenFromNote(onOpen: (place: TicketPlace) => void): void {
  useEffect(
    () =>
      desktop()?.onOpenTicket((ticketId) => {
        const projectId = projectOf.get(ticketId)

        if (projectId) {
          onOpen({ projectId, ticketId })
        }
      }),
    [onOpen],
  )
}
