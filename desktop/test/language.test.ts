import assert from 'node:assert/strict'
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { LANGUAGE_FILE, LanguageSetting } from '../src/language'

function withFile(run: (file: string) => void): void {
  const folder = mkdtempSync(join(tmpdir(), 'ks-language-'))
  try {
    run(join(folder, LANGUAGE_FILE))
  } finally {
    rmSync(folder, { recursive: true, force: true })
  }
}

test('without a choice the app is English, and only macOS asks, because its installer cannot', () =>
  withFile((file) => {
    assert.deepEqual(new LanguageSetting(file, 'win32').current, { language: 'en', ask: false })
    assert.deepEqual(new LanguageSetting(file, 'darwin').current, { language: 'en', ask: true })
    assert.equal(existsSync(file), false, 'looking saves nothing')
  }))

test('the choice of the installer counts from the first start and nobody asks again', () =>
  withFile((file) => {
    for (const language of ['en', 'vi'] as const) {
      writeFileSync(file, language)
      assert.deepEqual(new LanguageSetting(file, 'win32').current, { language, ask: false })
      assert.deepEqual(new LanguageSetting(file, 'darwin').current, { language, ask: false })
    }
  }))

test('a language that the user chooses later counts at once and after a restart', () =>
  withFile((file) => {
    const setting = new LanguageSetting(file, 'darwin')
    assert.deepEqual(setting.set('vi'), { language: 'vi', ask: false })
    assert.deepEqual(setting.current, { language: 'vi', ask: false })
    // Exactly this text: the installer compares it as it is.
    assert.equal(readFileSync(file, 'utf8'), 'vi')
    assert.deepEqual(new LanguageSetting(file, 'darwin').current, { language: 'vi', ask: false })
    setting.set('en')
    assert.deepEqual(new LanguageSetting(file, 'darwin').current, { language: 'en', ask: false })
  }))

test('a file with something else counts as no choice', () =>
  withFile((file) => {
    for (const broken of ['', 'fr', '{"language":"vi"}', 'constructor']) {
      writeFileSync(file, broken)
      assert.deepEqual(new LanguageSetting(file, 'win32').current, { language: 'en', ask: false }, broken)
    }
  }))

test('a choice that cannot be saved counts until the app ends', () =>
  withFile((file) => {
    const setting = new LanguageSetting(join(file, 'no', 'folder'), 'darwin')
    assert.deepEqual(setting.set('vi'), { language: 'vi', ask: false })
    assert.deepEqual(setting.current, { language: 'vi', ask: false })
  }))
