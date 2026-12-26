/** What KanbanShift Desktop gives the page. The same types are in desktop/src/contract.ts. */
export type DesktopUpdate =
  | { state: 'none' | 'checking' | 'unsupported' }
  | { state: 'available' | 'ready'; version: string; url: string }
  | { state: 'downloading'; version: string; percent: number }
  | { state: 'failed'; message: string }

export interface KanbanShiftDesktop {
  platform: 'win32' | 'darwin'
  version: string
  getUpdate(): Promise<DesktopUpdate>
  checkForUpdate(): Promise<DesktopUpdate>
  installUpdate(): Promise<{ installing: boolean; busy: string[] }>
  onUpdate(listener: (update: DesktopUpdate) => void): () => void
  notify(note: { title: string; body: string; ticketId?: string }): void
  /** The user clicked a note that has a ticket. */
  onOpenTicket(listener: (ticketId: string) => void): () => void
}

declare global {
  interface Window {
    kanbanshiftDesktop?: KanbanShiftDesktop
  }
}

/** Null in a browser. */
export const desktop = (): KanbanShiftDesktop | null => window.kanbanshiftDesktop ?? null
