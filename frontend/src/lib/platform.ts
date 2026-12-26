/** KanbanShift runs on the computer of the browser, so the browser knows its system. */
export const isMac = /\bMac/.test(navigator.userAgent)

/** Where secrets are, for texts. */
export const secretStore = isMac ? 'the macOS Keychain' : 'Windows Credential Manager'

export const recycleBin = isMac ? 'the Trash' : 'the Recycle Bin'

/** A shortcut as people read it on their keyboard: `Ctrl+Shift+F` is `⌘⇧F` on a Mac. */
export function shortcut(keys: string): string {
  return isMac ? keys.replace('Ctrl+', '⌘').replace('Shift+', '⇧').replace('Alt+', '⌥') : keys
}
