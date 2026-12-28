import type { SystemPreferences } from 'electron'

// How long a click counts. The page opens the microphone right after it.
const OPEN_MS = 10_000

// What Electron tells about a request, from the permission request and the permission check.
export interface MediaRequest {
  permission: string
  // The request comes from the window of the app. The window of a file has the same origin, so the address is not enough.
  ownPage: boolean
  isMainFrame: boolean
  requestingUrl: string | undefined
  securityOrigin: string | undefined
  mediaTypes: readonly string[] | undefined
}

// Closed except for a moment after the user clicked. It never allows a camera or the screen.
export class MicrophoneGate {
  private openUntil = 0

  constructor(private readonly now: () => number = Date.now) {}

  open(): void {
    this.openUntil = this.now() + OPEN_MS
  }

  close(): void {
    this.openUntil = 0
  }

  allows(request: MediaRequest, origin: string | null): boolean {
    return (
      this.now() < this.openUntil &&
      origin !== null &&
      request.permission === 'media' &&
      request.ownPage &&
      request.isMainFrame &&
      request.mediaTypes?.length === 1 &&
      request.mediaTypes[0] === 'audio' &&
      originOf(request.requestingUrl) === origin &&
      (request.securityOrigin === undefined || originOf(request.securityOrigin) === origin)
    )
  }
}

// A Mac shows its question once, and later answers with what the user chose. Windows only has a setting.
export async function systemAllowsMicrophone(platform: NodeJS.Platform, system: Pick<SystemPreferences, 'getMediaAccessStatus' | 'askForMediaAccess'>): Promise<boolean> {
  if (platform === 'darwin') {
    return system.askForMediaAccess('microphone')
  }

  const status = system.getMediaAccessStatus('microphone')
  return status !== 'denied' && status !== 'restricted'
}

function originOf(url: string | undefined): string | null {
  return url !== undefined && URL.canParse(url) ? new URL(url).origin : null
}
