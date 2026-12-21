import { useEffect } from 'react'
import { isInteractiveInputTarget } from './workspaceActions'
import { toggleLeftSidebar, toggleRightMainChanges, toggleRightSidebar } from './workspaceLayoutStore'

export interface UseWorkspaceShortcutsOptions {
  enabled: boolean
  ticketId: string | null
  nestedOverlayOpen?: boolean
}

/**
 * Registers workspace layout shortcuts while open:
 * - Ctrl+Shift+B: toggle Left Sidebar (Workspaces)
 * - Ctrl+Shift+C: toggle Changes pane (when no text selection is active)
 * - Ctrl+Shift+I: toggle Right Sidebar
 * Ignores interactive inputs and `.xterm` so terminal keystrokes are never hijacked.
 */
export function useWorkspaceShortcuts({
  enabled,
  ticketId,
  nestedOverlayOpen = false,
}: UseWorkspaceShortcutsOptions): void {
  useEffect(() => {
    if (!enabled || !ticketId) {
      return undefined
    }

    const onKeyDown = (event: KeyboardEvent) => {
      if (nestedOverlayOpen || event.defaultPrevented || event.altKey) {
        return
      }

      if (!(event.ctrlKey || event.metaKey) || !event.shiftKey) {
        return
      }

      if (isInteractiveInputTarget(event.target)) {
        return
      }

      const key = event.key.toLowerCase()

      if (key === 'b') {
        event.preventDefault()
        toggleLeftSidebar()
        return
      }

      if (key === 'i') {
        event.preventDefault()
        toggleRightSidebar()
        return
      }

      if (key === 'c') {
        const selection = typeof window.getSelection === 'function' ? window.getSelection()?.toString() ?? '' : ''

        if (selection.length > 0) {
          return
        }

        event.preventDefault()
        toggleRightMainChanges(ticketId)
      }
    }

    document.addEventListener('keydown', onKeyDown)
    return () => document.removeEventListener('keydown', onKeyDown)
  }, [enabled, ticketId, nestedOverlayOpen])
}
