// Compiles build/installer.nsh with the NSIS of electron-builder and runs it inside a small program that installs nothing.
// Every file it touches is in a temporary folder. Runs only with KANBANSHIFT_E2E=1 on Windows.
import assert from 'node:assert/strict'
import { execFile } from 'node:child_process'
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { after, before, beforeEach, test } from 'node:test'
import { promisify } from 'node:util'

const skip = process.env.KANBANSHIFT_E2E !== '1' || process.platform !== 'win32'
const run = promisify(execFile)
const build = join(import.meta.dirname, '..', 'build')
const ENGLISH = '1033'
const VIETNAMESE = '1066'

let folder: string
let program: string
let languageFile: string
let resultFile: string

// Stands for the dialog: notes what is selected at first, and answers with /answer=<language id or "cancel">.
const DIALOG = `!macroundef MUI_LANGDLL_DISPLAY
!macro MUI_LANGDLL_DISPLAY
  StrCpy $preselected $LANGUAGE
  \${GetParameters} $R0
  \${GetOptions} $R0 "/answer=" $LANGUAGE
  \${If} $LANGUAGE == "cancel"
    Abort
  \${EndIf}
!macroend`

function script(templates: string, plugins: string): string {
  // electron-builder sets every message in both languages, in English where it has no other text.
  const messages = [...readFileSync(join(templates, 'messages.yml'), 'utf8').matchAll(/^(\w+):/gm)].map(([, id]) => id)
  const texts = messages.flatMap((id) => ['ENGLISH', 'VIETNAMESE'].map((language) => `LangString ${id} \${LANG_${language}} "English ${id}"`))
  return `Unicode true
Name "KanbanShift"
OutFile "${program}"
RequestExecutionLevel user
!define PRODUCT_NAME "KanbanShift"
!define KS_DATA_FOLDER "${dirname(languageFile)}"
!addplugindir /x86-unicode "${plugins}"
!addincludedir "${build}"
!addincludedir "${templates}\\include"
!include "StdUtils.nsh"
!include "${join(build, 'installer.nsh')}"
!include "LogicLib.nsh"
!include "MUI2.nsh"
!include "FileFunc.nsh"
!macro _isUpdated _a _b _t _f
  \${StdUtils.TestParameter} $R9 "updated"
  StrCmp "$R9" "true" \`\${_t}\` \`\${_f}\`
!macroend
!define isUpdated \`"" isUpdated ""\`
Var preselected
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "Vietnamese"
${texts.join('\n')}
!insertmacro customHeader
${DIALOG}
Function .onInit
  !insertmacro preInit
  ; The question is over, so the rest needs no window.
  SetSilent silent
FunctionEnd
Section
  FileOpen $1 "${resultFile}" w
  FileWriteUTF16LE $1 "$preselected|$LANGUAGE|$(installing)"
  FileClose $1
  !insertmacro customInstall
SectionEnd
`
}

before(async () => {
  if (skip) {
    return
  }

  folder = mkdtempSync(join(tmpdir(), 'ks-installer-'))
  program = join(folder, 'language.exe')
  languageFile = join(folder, 'data', 'language.txt')
  resultFile = join(folder, 'result.txt')
  const require = createRequire(import.meta.url)
  const library = dirname(require.resolve('app-builder-lib/package.json'))
  const { getMakeNsisPath, getNsisPluginsPath } = require(join(library, 'out', 'toolsets', 'windows.js')) as {
    getMakeNsisPath(): Promise<{ path: string; env?: Record<string, string> }>
    getNsisPluginsPath(): Promise<string>
  }
  const [compiler, plugins] = await Promise.all([getMakeNsisPath(), getNsisPluginsPath()])
  const source = join(folder, 'language.nsi')
  writeFileSync(source, script(join(library, 'templates', 'nsis'), join(plugins, 'x86-unicode')))
  // Like electron-builder: a warning is an error.
  await run(compiler.path, ['-WX', '-V2', '-INPUTCHARSET', 'UTF8', source], { env: { ...process.env, ...compiler.env } })
})

beforeEach(() => {
  if (!skip) {
    rmSync(join(folder, 'data'), { recursive: true, force: true })
    rmSync(resultFile, { force: true })
  }
})

after(() => {
  if (!skip) {
    rmSync(folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 100 })
  }
})

const install = (...args: string[]) => run(program, args)

function result(): { preselected: string; language: string; text: string } {
  const [preselected, language, text] = readFileSync(resultFile, 'utf16le').replace(/^\uFEFF/, '').split('|')
  return { preselected, language, text }
}

async function save(language: string): Promise<void> {
  await install(`/answer=${language}`)
  rmSync(resultFile)
}

test('the dialog starts with English on every Windows, and English is saved', { skip }, async () => {
  await install(`/answer=${ENGLISH}`)
  assert.deepEqual(result(), { preselected: ENGLISH, language: ENGLISH, text: 'English installing' })
  assert.equal(readFileSync(languageFile, 'latin1'), 'en')
})

test('Vietnamese counts for the next window of the installer and for the app', { skip }, async () => {
  await install(`/answer=${VIETNAMESE}`)
  const { preselected, language, text } = result()
  const expected = /^LangString installing \$\{LANG_VIETNAMESE\} "(.+)"$/m.exec(readFileSync(join(build, 'installer.vi.nsh'), 'utf8'))![1]
  assert.deepEqual({ preselected, language, text }, { preselected: ENGLISH, language: VIETNAMESE, text: expected })
  assert.equal(readFileSync(languageFile, 'latin1'), 'vi')
})

test('Cancel saves nothing', { skip }, async () => {
  // NSIS ends with an error code here. What counts is what it left behind.
  await install('/answer=cancel').catch(() => {})
  assert.equal(existsSync(resultFile), false)
  assert.equal(existsSync(languageFile), false)
})

test('a silent install and an update never ask and save nothing', { skip }, async () => {
  // The last one has a window, but still belongs to an update.
  for (const args of [['/S'], ['/S', '--updated', '--force-run'], ['--updated', `/answer=${VIETNAMESE}`]]) {
    await install(...args)
    const { preselected, language } = result()
    assert.deepEqual({ preselected, language }, { preselected: '', language: ENGLISH }, args.join(' '))
    assert.equal(existsSync(languageFile), false, args.join(' '))
  }
})

test('a saved choice is used and stays, and nobody asks again', { skip }, async () => {
  await save(VIETNAMESE)
  // The answer would change the language if the dialog came.
  for (const args of [['/S', '--updated'], [`/answer=${ENGLISH}`]]) {
    await install(...args)
    const { preselected, language } = result()
    assert.deepEqual({ preselected, language }, { preselected: '', language: VIETNAMESE }, args.join(' '))
    assert.equal(readFileSync(languageFile, 'latin1'), 'vi')
  }
})
