// What the page gets as `window.kanbanshiftDesktop`. The web app has the same types.
export type DesktopUpdate =
  | { state: 'none' | 'checking' | 'unsupported' }
  // `manual`: this copy cannot replace itself, so the user loads the new version from the address.
  | { state: 'available'; version: string; url: string; manual: boolean }
  | { state: 'downloading'; version: string; url: string; percent: number }
  | { state: 'ready' | 'installing'; version: string; url: string }
  // The restart waits for this work.
  | { state: 'waiting'; version: string; url: string; busy: string[] }
  // `message` is in the language of the user.
  | { state: 'failed'; reason: 'check' | 'download' | 'stop' | 'install'; message: string }

export const LANGUAGES = ['en', 'vi'] as const
export type Language = (typeof LANGUAGES)[number]

export interface DesktopLanguage {
  language: Language
  // Nobody chose yet, and no installer could ask: the page asks before it shows anything else, and answers with setLanguage.
  ask: boolean
}

export const UPDATE_MODES = ['check', 'install', 'off'] as const
export type UpdateMode = (typeof UPDATE_MODES)[number]

export interface DesktopNote {
  title: string
  body: string
  ticketId?: string
}

export interface DictationStatus {
  // The recognizer is a program that the user installs.
  engine: 'ready' | 'missing'
  model: 'ready' | 'missing'
}

export interface DictationProgress {
  task: 'import' | 'download' | 'transcribe'
  percent: number
}

export type DictationSetup =
  | { state: 'ready' | 'canceled' }
  // `format`: not a model of whisper.cpp. `language`: a model for English only. `file`: it could not be read or copied.
  // `network`: only for a download, which the user can start again.
  | { state: 'failed'; reason: 'busy' | 'checksum' | 'format' | 'language' | 'space' | 'file' | 'network' }

// What the page sends: 16-bit samples, one channel.
export const DICTATION_SAMPLE_RATE = 16_000
export const DICTATION_MAX_SECONDS = 120

export type DictationResult =
  | { state: 'done'; text: string }
  // `empty`: silence, or no words in it.
  | { state: 'empty' | 'canceled' }
  // `audio`: the page sent something else than sound. `setup`: the recognizer or the model is missing or damaged.
  | { state: 'failed'; reason: 'busy' | 'audio' | 'setup' | 'engine' }

// `denied`: the system does not allow it. `click`: call this again from a click or a key of the user.
export type MicrophoneAccess = 'ready' | 'denied' | 'click'

// Speech to text on this computer. One thing runs at a time. When the page loads again or closes, it is canceled.
export interface DesktopDictation {
  // `help` is the next step for the user, in their language. Null when everything is ready.
  getStatus(): Promise<DictationStatus & { help: string | null }>
  // Lets the user choose a model file. `sha256` is the checksum that its publisher shows.
  importModel(sha256: string): Promise<DictationSetup>
  // Loads the one model that this app names. Call it only after the user agreed to what `help` says about its size and source.
  downloadModel(): Promise<DictationSetup>
  // Only in a click. For a few seconds after "ready" the page may call getUserMedia({ audio }), without video.
  openMicrophone(): Promise<MicrophoneAccess>
  // 16-bit samples of one channel at DICTATION_SAMPLE_RATE, at most DICTATION_MAX_SECONDS.
  transcribe(audio: ArrayBuffer, language: Language): Promise<DictationResult>
  // Ends the import, the download or the recognition. Its own call answers "canceled".
  cancel(): Promise<void>
  onProgress(listener: (progress: DictationProgress) => void): () => void
}

export interface KanbanShiftDesktop {
  platform: 'win32' | 'darwin'
  version: string
  // From the moment this page loaded, so that it draws in the right language at once. It does not follow setLanguage.
  initialLanguage: DesktopLanguage
  getLanguage(): Promise<DesktopLanguage>
  // Saved for the user. It changes the texts of the app around the page and restarts nothing.
  setLanguage(language: Language): Promise<DesktopLanguage>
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
  dictation: DesktopDictation
}

export const CHANNELS = {
  initialLanguage: 'desktop:initial-language',
  getLanguage: 'desktop:get-language',
  setLanguage: 'desktop:set-language',
  getUpdate: 'desktop:get-update',
  checkForUpdate: 'desktop:check-for-update',
  installUpdate: 'desktop:install-update',
  cancelUpdate: 'desktop:cancel-update',
  getUpdateMode: 'desktop:get-update-mode',
  setUpdateMode: 'desktop:set-update-mode',
  updateChanged: 'desktop:update-changed',
  notify: 'desktop:notify',
  openTicket: 'desktop:open-ticket',
  getDictation: 'desktop:get-dictation',
  importDictationModel: 'desktop:import-dictation-model',
  downloadDictationModel: 'desktop:download-dictation-model',
  openMicrophone: 'desktop:open-microphone',
  transcribe: 'desktop:transcribe',
  cancelDictation: 'desktop:cancel-dictation',
  dictationProgress: 'desktop:dictation-progress'
} as const

export const VERSION_ARGUMENT = '--kanbanshift-version='
