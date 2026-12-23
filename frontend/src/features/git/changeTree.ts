export interface ChangeFolderRow<T> {
  kind: 'folder'
  /** Empty for the repository folder itself. */
  path: string
  name: string
  depth: number
  /** Every file below it, also when the folder is closed. */
  files: T[]
}

export interface ChangeFileRow<T> {
  kind: 'file'
  file: T
  name: string
  depth: number
}

export type ChangeRow<T> = ChangeFolderRow<T> | ChangeFileRow<T>

interface Folder<T> {
  path: string
  name: string
  folders: Map<string, Folder<T>>
  own: ChangeFileRow<T>[]
  files: T[]
}

/**
 * The changed files as the rows of a tree below the repository folder. A folder that only holds one other folder shares its row with it,
 * as in an IDE. Files must come in folder-first order; the rows keep it.
 */
export function changeRows<T extends { path: string }>(files: readonly T[], rootName: string, closed: ReadonlySet<string>): ChangeRow<T>[] {
  const root: Folder<T> = { path: '', name: rootName, folders: new Map(), own: [], files: [] }

  for (const file of files) {
    const segments = file.path.replace(/\/+$/, '').split('/')
    const name = segments.pop()!
    let folder = root
    folder.files.push(file)

    for (const segment of segments) {
      const path = folder.path ? `${folder.path}/${segment}` : segment
      const next = folder.folders.get(segment) ?? { path, name: segment, folders: new Map(), own: [], files: [] }
      folder.folders.set(segment, next)
      folder = next
      folder.files.push(file)
    }

    folder.own.push({ kind: 'file', file, name, depth: 0 })
  }

  const rows: ChangeRow<T>[] = []

  const add = (folder: Folder<T>, depth: number) => {
    let shown = folder
    let name = folder.name

    while (shown !== root && shown.own.length === 0 && shown.folders.size === 1) {
      shown = [...shown.folders.values()][0]!
      name += `/${shown.name}`
    }

    rows.push({ kind: 'folder', path: shown.path, name, depth, files: shown.files })

    if (closed.has(shown.path)) {
      return
    }

    for (const child of shown.folders.values()) {
      add(child, depth + 1)
    }

    for (const file of shown.own) {
      rows.push({ ...file, depth: depth + 1 })
    }
  }

  if (files.length > 0) {
    add(root, 0)
  }

  return rows
}
