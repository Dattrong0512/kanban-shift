// What the installer and the app must agree on. installer.e2e.ts runs the real NSIS compiler.
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { test } from 'node:test'
import { LANGUAGE_FILE } from '../src/language'

const root = join(import.meta.dirname, '..')
const read = (...path: string[]) => readFileSync(join(root, ...path), 'utf8')

test('the installer stays per user, without elevation, and knows both languages', () => {
  const config = read('electron-builder.yml')
  for (const line of ['oneClick: true', 'perMachine: false', 'allowElevation: false', 'deleteAppDataOnUninstall: false', 'installerLanguages: [en_US, vi_VN]']) {
    assert.match(config, new RegExp(`^  ${line.replace(/[[\]]/g, '\\$&')}$`, 'm'))
  }
  // The dialog of electron-builder would also ask when a choice is saved.
  assert.doesNotMatch(config, /displayLanguageSelector/)
})

test('the installer writes the file that the app reads', () => {
  const script = read('build', 'installer.nsh')
  assert.ok(script.includes('KS_DATA_FOLDER "$LOCALAPPDATA\\KanbanShift Desktop"'))
  assert.ok(script.includes(`KS_LANGUAGE_FILE "\${KS_DATA_FOLDER}\\${LANGUAGE_FILE}"`))
  assert.match(read('src', 'settings.ts'), /process\.env\.LOCALAPPDATA[^]*'KanbanShift Desktop'/)
})

test('every message of the installer has a Vietnamese text', () => {
  const messages = read('node_modules', 'app-builder-lib', 'templates', 'nsis', 'messages.yml')
  const own = [...read('build', 'installer.vi.nsh').matchAll(/^LangString (\w+) \$\{LANG_VIETNAMESE\} "(.+)"$/gm)]
  const translated = new Map(own.map(([, id, value]) => [id, value]))
  const parts = messages.split(/^(?=\w+:)/m).filter((part) => /^\w+:/.test(part))
  assert.ok(parts.length > 5)
  for (const part of parts) {
    const id = part.slice(0, part.indexOf(':'))
    const english = /^ {2}en: (.*)$/m.exec(part)![1]
    const value = translated.get(id) ?? /^ {2}vi: (.*)$/m.exec(part)?.[1]
    assert.ok(value, id)
    assert.equal(value.includes('${PRODUCT_NAME}'), english.includes('${PRODUCT_NAME}'), id)
    translated.delete(id)
  }
  assert.deepEqual([...translated.keys()], [], 'texts that no message uses')
})
