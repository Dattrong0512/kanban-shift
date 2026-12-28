/** What KanbanShift Desktop gives the page. The same types are in desktop/src/contract.ts. */
export type DesktopUpdate =
  | { state: 'none' | 'checking' | 'unsupported' }
  /** `manual`: this copy cannot replace itself, so the user loads the new version from the address. */
  | { state: 'available'; version: string; url: string; manual: boolean }
  | { state: 'downloading'; version: string; url: string; percent: number }
  | { state: 'ready' | 'installing'; version: string; url: string }
  /** The restart waits for this work. */
  | { state: 'waiting'; version: string; url: string; busy: string[] }
  /** `message` is in the language of the user. `reason` is optional for compatibility with legacy mocks. */
  | { state: 'failed'; reason?: 'check' | 'download' | 'stop' | 'install'; message: string }

export const LANGUAGES = ['en', 'vi'] as const
export type Language = (typeof LANGUAGES)[number]

export interface DesktopLanguage {
  language: Language
  /** Nobody chose yet, and no installer could ask: the page asks before showing anything else, and answers with setLanguage. */
  ask: boolean
}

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
  /** From the moment this page loaded, so that it draws in the right language at once. It does not follow setLanguage. */
  initialLanguage: DesktopLanguage
  getLanguage(): Promise<DesktopLanguage>
  /** Saved for the user. It changes the texts of the app around the page and restarts nothing. */
  setLanguage(language: Language): Promise<DesktopLanguage>
  getUpdate(): Promise<DesktopUpdate>
  checkForUpdate(): Promise<DesktopUpdate>
  installUpdate(): Promise<DesktopUpdate>
  cancelUpdate(): Promise<DesktopUpdate>
  getUpdateMode(): Promise<UpdateMode>
  setUpdateMode(mode: UpdateMode): Promise<UpdateMode>
  onUpdate(listener: (update: DesktopUpdate) => void): () => void
  notify(note: DesktopNote): void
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
