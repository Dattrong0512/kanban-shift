// What the page gets as `window.kanbanshiftDesktop`. The web app has the same types.
export type DesktopUpdate =
  | { state: 'none' | 'checking' | 'unsupported' }
  | { state: 'available' | 'ready'; version: string; url: string }
  | { state: 'downloading'; version: string; percent: number }
  | { state: 'failed'; message: string }

export interface InstallResult {
  installing: boolean
  busy: string[]
}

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
  installUpdate(): Promise<InstallResult>
  onUpdate(listener: (update: DesktopUpdate) => void): () => void
  notify(note: DesktopNote): void
  // The user clicked a note that has a ticket.
  onOpenTicket(listener: (ticketId: string) => void): () => void
}

export const CHANNELS = {
  getUpdate: 'desktop:get-update',
  checkForUpdate: 'desktop:check-for-update',
  installUpdate: 'desktop:install-update',
  updateChanged: 'desktop:update-changed',
  notify: 'desktop:notify',
  openTicket: 'desktop:open-ticket'
} as const

export const VERSION_ARGUMENT = '--kanbanshift-version='
