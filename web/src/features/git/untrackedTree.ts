import type { FileChange } from '../../lib/git'

export interface UntrackedFolderNode {
  kind: 'folder'
  name: string
  path: string
  fileCount: number
  children: UntrackedTreeNode[]
}

export interface UntrackedFileNode {
  kind: 'file'
  name: string
  path: string
  file: FileChange
}

export type UntrackedTreeNode = UntrackedFolderNode | UntrackedFileNode

interface MutableFolder {
  name: string
  path: string
  folders: Map<string, MutableFolder>
  files: UntrackedFileNode[]
}

function finalizeFolder(folder: MutableFolder): UntrackedFolderNode {
  const subFolders = [...folder.folders.values()]
    .sort((a, b) => a.name.localeCompare(b.name))
    .map(finalizeFolder)
  const files = [...folder.files].sort((a, b) => a.name.localeCompare(b.name))
  const children: UntrackedTreeNode[] = [...subFolders, ...files]
  const fileCount = subFolders.reduce((sum, node) => sum + node.fileCount, 0) + files.length

  return {
    kind: 'folder',
    name: folder.name,
    path: folder.path,
    fileCount,
    children,
  }
}

/** Groups untracked file paths into an expandable/collapsible folder tree while keeping root files at top level. */
export function buildUntrackedTree(files: readonly FileChange[]): UntrackedTreeNode[] {
  const root: MutableFolder = {
    name: '',
    path: '',
    folders: new Map(),
    files: [],
  }

  for (const file of files) {
    const normalized = file.path.replace(/\\/g, '/').replace(/^\/+|\/+$/g, '')

    if (!normalized) {
      continue
    }

    const segments = normalized.split('/')

    if (segments.length === 1) {
      root.files.push({
        kind: 'file',
        name: segments[0]!,
        path: file.path,
        file,
      })
      continue
    }

    let current = root
    let prefix = ''

    for (let i = 0; i < segments.length - 1; i += 1) {
      const seg = segments[i]!
      prefix = prefix ? `${prefix}/${seg}` : seg
      let next = current.folders.get(seg)

      if (!next) {
        next = {
          name: seg,
          path: prefix,
          folders: new Map(),
          files: [],
        }
        current.folders.set(seg, next)
      }

      current = next
    }

    current.files.push({
      kind: 'file',
      name: segments[segments.length - 1]!,
      path: file.path,
      file,
    })
  }

  return finalizeFolder(root).children
}

/** Collects every folder path in an untracked tree so folders can start expanded cleanly. */
export function collectUntrackedFolderPaths(nodes: readonly UntrackedTreeNode[]): string[] {
  const result: string[] = []

  for (const node of nodes) {
    if (node.kind === 'folder') {
      result.push(node.path)
      result.push(...collectUntrackedFolderPaths(node.children))
    }
  }

  return result
}
