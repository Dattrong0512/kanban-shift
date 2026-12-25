import { shortcut } from '../../lib/platform'
export interface WorkspaceShortcutMeta {
  id: 'toggleLeftSidebar' | 'toggleMainPane' | 'toggleRightSidebar'
  label: string
  shortcut: string
}

export const WORKSPACE_SHORTCUTS: Record<WorkspaceShortcutMeta['id'], WorkspaceShortcutMeta> = {
  toggleLeftSidebar: {
    id: 'toggleLeftSidebar',
    label: 'Workspaces sidebar',
    shortcut: shortcut('Ctrl+Shift+B'),
  },
  toggleMainPane: {
    id: 'toggleMainPane',
    label: 'Main pane',
    shortcut: shortcut('Ctrl+Shift+C'),
  },
  toggleRightSidebar: {
    id: 'toggleRightSidebar',
    label: 'Right sidebar',
    shortcut: shortcut('Ctrl+Shift+I'),
  },
}

/**
 * Returns true when keyboard events originate from an interactive input control or an xterm.js terminal
 * so workspace shortcuts never hijack user typing or shell keystrokes.
 */
export function isInteractiveInputTarget(target: EventTarget | null): boolean {
  if (!(target instanceof Element)) {
    return false
  }

  if (target.closest('.xterm')) {
    return true
  }

  if (target instanceof HTMLElement && target.isContentEditable) {
    return true
  }

  const tag = target.tagName.toUpperCase()

  if (tag === 'TEXTAREA' || tag === 'SELECT') {
    return true
  }

  if (tag === 'INPUT') {
    const type = (target as HTMLInputElement).type.toLowerCase()
    return type !== 'checkbox' && type !== 'radio' && type !== 'button' && type !== 'submit'
  }

  return false
}
