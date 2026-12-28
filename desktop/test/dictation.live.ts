// The real recognizer with a recording that we may use. Never part of "npm test": run "npm run test:live" on each kind of computer.
// KANBANSHIFT_LIVE_DICTATION_MODEL   the model file
// KANBANSHIFT_LIVE_DICTATION_SHA256  its checksum, from the page of the publisher
// KANBANSHIFT_LIVE_DICTATION_SOUND   the recording: samples of 16 bits, one channel, 16 kHz, without a header
// KANBANSHIFT_LIVE_DICTATION_TEXT    a UTF-8 text file with what it says
import assert from 'node:assert/strict'
import { mkdtempSync, readFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { DICTATION_SAMPLE_RATE } from '../src/contract'
import { Dictation } from '../src/dictation'
import { findEngine } from '../src/whisper'

const { KANBANSHIFT_LIVE_DICTATION_MODEL: model, KANBANSHIFT_LIVE_DICTATION_SHA256: sha256, KANBANSHIFT_LIVE_DICTATION_SOUND: sound, KANBANSHIFT_LIVE_DICTATION_TEXT: expected } = process.env
const words = (value: string) => value.normalize('NFC').toLowerCase().match(/[\p{L}\p{N}]+/gu) ?? []

test('this computer has a recognizer or not', async (t) => {
  t.diagnostic((await findEngine()) ? 'whisper-cli is there' : 'whisper-cli is missing')
})

test('a Vietnamese recording becomes the right words, accents included', { skip: !(model && sha256 && sound && expected) }, async (t) => {
  const folder = mkdtempSync(join(tmpdir(), 'ks-dictation-live-'))
  t.after(() => rmSync(folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 100 }))
  const dictation = new Dictation({ folder, findEngine: () => findEngine(), pickModel: async () => model!, onProgress: () => {} })
  assert.deepEqual(await dictation.importModel(sha256), { state: 'ready' })
  const audio = new Uint8Array(readFileSync(sound!)).buffer
  const start = performance.now()
  const result = await dictation.transcribe(audio, 'vi')
  const seconds = (performance.now() - start) / 1000
  assert.equal(result.state, 'done')
  const spoken = audio.byteLength / 2 / DICTATION_SAMPLE_RATE
  t.diagnostic(`${process.platform} ${process.arch}: ${seconds.toFixed(1)} s for ${spoken.toFixed(1)} s of speech`)
  assert.deepEqual(words((result as { text: string }).text), words(readFileSync(expected!, 'utf8')))
})
