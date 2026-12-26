// "external" opens in the browser of the user.
export type Decision = 'allow' | 'external' | 'block'

const LOOPBACK = new Set(['127.0.0.1', 'localhost', '[::1]'])
// The page copies text and pastes into the terminal. It needs nothing else.
const ALLOWED_PERMISSIONS = new Set(['clipboard-read', 'clipboard-sanitized-write'])

// Null when the text is not the address of a backend on this computer.
export function backendOrigin(url: unknown): string | null {
  const parsed = typeof url === 'string' ? parse(url) : null
  if (!parsed || parsed.protocol !== 'http:' || !LOOPBACK.has(parsed.hostname) || parsed.username !== '' || parsed.password !== '') {
    return null
  }

  return parsed.origin
}

// Where the window itself may go.
export function decideNavigation(url: string, origin: string | null): Decision {
  const parsed = parse(url)
  if (!parsed) {
    return 'block'
  }

  // The origin of a "blob:" address is the page that made it, but it is not a page of the backend.
  if (parsed.protocol === 'http:' && parsed.origin === origin) {
    return 'allow'
  }

  return isWebLink(parsed) ? 'external' : 'block'
}

// Only a file of the backend, such as a screenshot of a test, gets a window of its own. The app itself stays in one window.
export function decideNewWindow(url: string, origin: string | null): Decision {
  const decision = decideNavigation(url, origin)
  return decision === 'allow' && !parse(url)!.pathname.startsWith('/api/') ? 'block' : decision
}

export function isPermissionAllowed(permission: string, requestingUrl: string, origin: string | null): boolean {
  return origin !== null && ALLOWED_PERMISSIONS.has(permission) && parse(requestingUrl)?.origin === origin
}

function isWebLink(url: URL): boolean {
  // A password in a link is a common way to hide the real address.
  return (url.protocol === 'https:' || url.protocol === 'http:') && url.username === '' && url.password === ''
}

function parse(url: string): URL | null {
  return URL.canParse(url) ? new URL(url) : null
}
