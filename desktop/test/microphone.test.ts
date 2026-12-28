// Who may use the microphone, and when. No test here opens a real one.
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { test } from 'node:test'
import { MicrophoneGate, systemAllowsMicrophone, type MediaRequest } from '../src/microphone'

const ORIGIN = 'http://127.0.0.1:5123'
const read = (...path: string[]) => readFileSync(join(import.meta.dirname, '..', ...path), 'utf8')

const request = (changes: Partial<MediaRequest> = {}): MediaRequest => ({
  permission: 'media',
  ownPage: true,
  isMainFrame: true,
  requestingUrl: `${ORIGIN}/tickets/1`,
  securityOrigin: `${ORIGIN}/`,
  mediaTypes: ['audio'],
  ...changes
})

test('the microphone is closed until the user asks for it, and closes again by itself', () => {
  let now = 1_000_000
  const gate = new MicrophoneGate(() => now)
  assert.equal(gate.allows(request(), ORIGIN), false)

  gate.open()
  assert.equal(gate.allows(request(), ORIGIN), true)

  now += 60_000
  assert.equal(gate.allows(request(), ORIGIN), false)
})

test('a page that goes away takes the permission with it', () => {
  const gate = new MicrophoneGate()
  gate.open()
  gate.close()
  assert.equal(gate.allows(request(), ORIGIN), false)
})

test('an open microphone is only for sound, in the main frame of the workspace', () => {
  const gate = new MicrophoneGate()
  gate.open()
  const refused: Record<string, Partial<MediaRequest>> = {
    'the camera': { mediaTypes: ['video'] },
    'the camera together with the microphone': { mediaTypes: ['audio', 'video'] },
    'an unknown device': { mediaTypes: ['unknown'] },
    'no device': { mediaTypes: [] },
    'no list of devices': { mediaTypes: undefined },
    'the screen': { permission: 'display-capture' },
    'a frame inside the page': { isMainFrame: false },
    'the window of a file, which has the same origin': { ownPage: false },
    'another port': { requestingUrl: 'http://127.0.0.1:5124/' },
    'another site': { requestingUrl: 'https://example.com/' },
    'no address': { requestingUrl: undefined },
    'another security origin': { securityOrigin: 'https://example.com/' }
  }
  for (const [what, changes] of Object.entries(refused)) {
    assert.equal(gate.allows(request(changes), ORIGIN), false, what)
  }

  assert.equal(gate.allows(request(), null), false, 'a page of this app')
  // Electron does not always name it. The address of the frame still counts.
  assert.equal(gate.allows(request({ securityOrigin: undefined }), ORIGIN), true)
})

test('the system decides first: a Mac asks the user, and Windows has a setting', async () => {
  const system = (status: 'granted' | 'denied' | 'restricted' | 'not-determined' | 'unknown', answer: boolean) => ({
    getMediaAccessStatus: () => status,
    askForMediaAccess: async () => answer
  })
  assert.equal(await systemAllowsMicrophone('darwin', system('not-determined', true)), true)
  assert.equal(await systemAllowsMicrophone('darwin', system('not-determined', false)), false)
  const windows = { granted: true, unknown: true, 'not-determined': true, denied: false, restricted: false } as const
  for (const [status, allowed] of Object.entries(windows)) {
    // Windows cannot ask, so its answer must not count.
    assert.equal(await systemAllowsMicrophone('win32', system(status as keyof typeof windows, !allowed)), allowed, status)
  }
})

test('the Mac app may ask for the microphone and never for the camera', () => {
  const entitlements = read('build', 'entitlements.mac.plist')
  assert.match(entitlements, /<key>com\.apple\.security\.device\.audio-input<\/key>\s*<true\/>/)
  assert.doesNotMatch(entitlements, /device\.camera/)

  const config = read('electron-builder.yml')
  assert.match(config, /^ {2}extendInfo:\n {4}NSMicrophoneUsageDescription: \S.+$/m)
  assert.doesNotMatch(config, /NSCameraUsageDescription/)
})
