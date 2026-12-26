// What the page gets as `window.kanbanshiftDesktop`. The web app has the same types.
export type DesktopUpdate =
  | { state: 'none' | 'checking' | 'unsupported' }
  // `manual`: this copy cannot replace itself, so the user loads the new version from the address.
  | { state: 'available'; version: string; url: string; manual: boolean }
  | { state: 'downloading'; version: string; url: string; percent: number }
  | { state: 'ready' | 'installing'; version: string; url: string }
  // The restart waits for this work.
  | { state: 'waiting'; version: string; url: string; busy: string[] }
  | { state: 'failed'; message: string }

export const UPDATE_MODES = ['check', 'install', 'off'] as const
export type UpdateMode = (typeof UPDATE_MODES)[number]

export interface DesktopNote {
  title: string
  body: string
  ticketId?: string
}

export interface KanbanShiftDesktop {
  platform: 'win32' | 'darwin'
  version: string
  getUpdate(): Promise<DesktopUpdate>
  checkForUpdate(): Promise<DesktopUpdate>
  installUpdate(): Promise<DesktopUpdate>
  cancelUpdate(): Promise<DesktopUpdate>
  getUpdateMode(): Promise<UpdateMode>
  setUpdateMode(mode: UpdateMode): Promise<UpdateMode>
  onUpdate(listener: (update: DesktopUpdate) => void): () => void
  notify(note: DesktopNote): void
  // The user clicked a note that has a ticket.
  onOpenTicket(listener: (ticketId: string) => void): () => void
}

export const CHANNELS = {
  getUpdate: 'desktop:get-update',
  checkForUpdate: 'desktop:check-for-update',
  installUpdate: 'desktop:install-update',
  cancelUpdate: 'desktop:cancel-update',
  getUpdateMode: 'desktop:get-update-mode',
  setUpdateMode: 'desktop:set-update-mode',
  updateChanged: 'desktop:update-changed',
  notify: 'desktop:notify',
  openTicket: 'desktop:open-ticket'
} as const

export const VERSION_ARGUMENT = '--kanbanshift-version='
