// The one file that dictation may load from the internet, and only after the user asked for it.
export interface ModelSource {
  url: string
  bytes: number
  sha256: string
}

// "base" for many languages, from the whisper.cpp project (MIT, see THIRD_PARTY_NOTICES.md). The address names a commit, so the file behind it never changes.
export const MODEL_SOURCE: ModelSource = {
  url: 'https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base.bin',
  bytes: 147_951_465,
  sha256: '60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe'
}

// The publisher and its file servers.
const HOST = /^(?:huggingface\.co|(?:[a-z0-9-]+\.)+(?:huggingface\.co|hf\.co))$/
const MAX_REDIRECTS = 5

export class DownloadError extends Error {}

// Exactly the bytes of the source, or an error. Whether they are the right ones is for the caller to check.
export async function* download(source: ModelSource, signal: AbortSignal): AsyncGenerator<Uint8Array> {
  let done = 0
  try {
    const response = await request(source.url, signal)
    const length = response.headers.get('content-length')
    if (response.status !== 200 || !response.body || (length !== null && Number(length) !== source.bytes)) {
      await response.body?.cancel()
      throw new DownloadError('The answer is not the file.')
    }

    for await (const chunk of response.body) {
      done += chunk.length
      if (done > source.bytes) {
        throw new DownloadError('The file is too long.')
      }

      yield chunk
    }
  } catch (error) {
    throw error instanceof DownloadError ? error : new DownloadError('The connection failed.')
  }

  if (done !== source.bytes) {
    throw new DownloadError('The file is too short.')
  }
}

// Follows redirects by hand, because each step has to stay on an encrypted address of the publisher.
async function request(address: string, signal: AbortSignal): Promise<Response> {
  let url = nextAddress(address, address)
  for (let redirects = 0; redirects <= MAX_REDIRECTS; redirects++) {
    // The length of the answer must be the one of the file, so it must not be compressed.
    const response = await fetch(url, { redirect: 'manual', credentials: 'omit', headers: { 'accept-encoding': 'identity' }, signal })
    if (response.status < 300 || response.status > 399) {
      return response
    }

    await response.body?.cancel()
    url = nextAddress(response.headers.get('location'), url)
  }

  throw new DownloadError('Too many redirects.')
}

function nextAddress(location: string | null, from: string): string {
  const next = location === null ? null : URL.parse(location, from)
  if (!next || next.protocol !== 'https:' || next.port !== '' || next.username !== '' || next.password !== '' || !HOST.test(next.hostname)) {
    throw new DownloadError('The redirect leaves the publisher.')
  }

  return next.href
}
