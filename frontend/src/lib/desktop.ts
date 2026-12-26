/** What KanbanShift Desktop gives the page. The same types are in desktop/src/contract.ts. */
export type DesktopUpdate =
  | { state: 'none' | 'checking' | 'unsupported' }
  /** `manual`: this copy cannot replace itself, so the user loads the new version from the address. */
  | { state: 'available'; version: string; url: string; manual: boolean }
  | { state: 'downloading'; version: string; url: string; percent: number }
  | { state: 'ready' | 'installing'; version: string; url: string }
  /** The restart waits for this work. */
  | { state: 'waiting'; version: string; url: string; busy: string[] }
  | { state: 'failed'; message: string }

export type UpdateMode = 'check' | 'install' | 'off'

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
