import { execFile } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { constants } from 'node:fs'
import { cp, mkdir, open, readdir, rename, rm, stat } from 'node:fs/promises'
import { join, sep } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { Problem } from './problem'

const PARTS = ['backend', 'terminal-daemon', 'tools']
const RENAME_TRIES = 40
const RENAME_WAIT_MS = 100
// Folders with this end are never started: a copy that is not finished, or an old one on its way out.
const UNFINISHED = '.tmp'
// Never touch a folder that this file did not make.
const OWN_NAME = /^\d+\.\d+\.\d+/

export interface RuntimeOptions {
  // The folder with the parts, inside the installed app.
  source: string
  // The folder with one folder for each version.
  root: string
  version: string
}

// Copies the programs out of the installed app, so that an update never replaces a file in use. Returns the folder to start them from.
export async function prepareRuntime({ source, root, version }: RuntimeOptions): Promise<string> {
  const target = join(root, version)
  if (await isComplete(source, target)) {
    return target
  }

  try {
    await mkdir(root, { recursive: true })
    const temporary = join(root, `${version}-${randomBytes(4).toString('hex')}${UNFINISHED}`)
    for (const part of PARTS) {
      await cp(join(source, part), join(temporary, part), { recursive: true, errorOnExist: true, force: false })
    }

    await moveAside(target)
    await renameWithPatience(temporary, target)
  } catch {
    throw new Problem('KanbanShift could not prepare its files.', 'Check that the disk has free space. If KanbanShift still runs, stop it and try again.')
  }

  return target
}

// Removes the folders of other versions, but none whose programs still run: terminals go on in an old one after an update.
export async function removeOldRuntimes(root: string, version: string): Promise<void> {
  const names = (await readdir(root, { withFileTypes: true })).filter((entry) => entry.isDirectory() && OWN_NAME.test(entry.name) && entry.name !== version)
  for (const { name } of names) {
    const folder = join(root, name)
    try {
      if (await isInUse(folder)) {
        continue
      }

      // First the name, so that half a folder never looks like a version.
      const doomed = name.endsWith(UNFINISHED) ? folder : `${folder}-${randomBytes(4).toString('hex')}${UNFINISHED}`
      await rename(folder, doomed)
      await rm(doomed, { recursive: true, force: true })
    } catch {
      // The next start tries again.
    }
  }
}

// True when every file is there with its size. A security program may have removed one.
async function isComplete(source: string, target: string): Promise<boolean> {
  try {
    const checks = PARTS.map(async (part) => {
      const files = await filesIn(join(source, part))
      const same = await Promise.all(files.map(async (file) => (await stat(join(source, part, file))).size === (await stat(join(target, part, file))).size))
      return files.length > 0 && same.every(Boolean)
    })
    return (await Promise.all(checks)).every(Boolean)
  } catch {
    return false
  }
}

async function filesIn(folder: string): Promise<string[]> {
  const entries = await readdir(folder, { recursive: true, withFileTypes: true })
  return entries.filter((entry) => entry.isFile()).map((entry) => join(entry.parentPath, entry.name).slice(folder.length + 1))
}

async function moveAside(target: string): Promise<void> {
  try {
    await stat(target)
  } catch {
    return
  }

  await renameWithPatience(target, `${target}-${randomBytes(4).toString('hex')}${UNFINISHED}`)
}

// Security software often looks into new files for a moment, and Windows does not rename a folder meanwhile.
async function renameWithPatience(from: string, to: string): Promise<void> {
  for (let attempt = 1; ; attempt++) {
    try {
      await rename(from, to)
      return
    } catch (error) {
      if (attempt >= RENAME_TRIES || !['EPERM', 'EACCES', 'EBUSY'].includes((error as NodeJS.ErrnoException).code ?? '')) {
        throw error
      }
    }

    await delay(RENAME_WAIT_MS)
  }
}

async function isInUse(folder: string): Promise<boolean> {
  if (process.platform !== 'win32') {
    return (await runningCommands()).includes(folder + sep)
  }

  // Windows does not open a running program for writing.
  const programs = (await filesIn(folder)).filter((file) => file.toLowerCase().endsWith('.exe'))
  for (const program of programs) {
    try {
      const file = await open(join(folder, program), constants.O_RDWR)
      await file.close()
    } catch {
      return true
    }
  }

  return false
}

// When the list cannot be read the folder counts as used.
function runningCommands(): Promise<string> {
  return new Promise((resolve, reject) => {
    execFile('/bin/ps', ['-A', '-ww', '-o', 'args='], { maxBuffer: 32 * 1024 * 1024 }, (error, stdout) => (error ? reject(error) : resolve(stdout)))
  })
}
