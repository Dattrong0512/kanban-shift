import { api } from '../../../lib/api'
import { isPlainObject } from './automationApi'

export type ManifestSchemaDefName =
  | 'hooksManifest'
  | 'verificationManifest'
  | 'permissionsManifest'
  | 'mcpManifest'
  | 'skillFrontmatter'

export interface JsonSchemaNode {
  $ref?: string
  $defs?: Record<string, JsonSchemaNode>
  type?: string | readonly string[]
  enum?: readonly unknown[]
  const?: unknown
  oneOf?: readonly JsonSchemaNode[]
  anyOf?: readonly JsonSchemaNode[]
  allOf?: readonly JsonSchemaNode[]
  not?: JsonSchemaNode
  required?: readonly string[]
  properties?: Record<string, JsonSchemaNode>
  additionalProperties?: boolean | JsonSchemaNode
  items?: JsonSchemaNode
  minItems?: number
  maxItems?: number
  uniqueItems?: boolean
  minLength?: number
  maxLength?: number
  pattern?: string
  minimum?: number
  maximum?: number
  format?: string
  description?: string
  default?: unknown
}

export interface JsonSchemaDocument extends JsonSchemaNode {
  $schema?: string
  $id?: string
  title?: string
  $defs: Record<string, JsonSchemaNode>
}

const SCHEMA_PATH = '/api/agent-config/schema'
const MAX_SKILL_ENTRIES = 32
const MAX_SKILL_BODY_LENGTH = 16_000

let cachedSchema: JsonSchemaDocument | null = null
let pendingSchemaLoad: Promise<JsonSchemaDocument | null> | null = null

function isSchemaDocument(raw: unknown): raw is JsonSchemaDocument {
  if (!isPlainObject(raw) || !isPlainObject(raw.$defs)) {
    return false
  }

  return Object.keys(raw.$defs).length > 0
}

/** Returns the in-memory cached schema document when already loaded. */
export function getCachedManifestSchema(): JsonSchemaDocument | null {
  return cachedSchema
}

/** Clears the cached schema document (intended for unit tests). */
export function resetManifestSchemaCache(): void {
  cachedSchema = null
  pendingSchemaLoad = null
}

/**
 * Loads the shared repository manifest JSON Schema from `/api/agent-config/schema`
 * and caches it once in memory. Returns `null` when unavailable (e.g. unstubbed unit tests).
 */
export async function loadManifestSchema(): Promise<JsonSchemaDocument | null> {
  if (cachedSchema) {
    return cachedSchema
  }

  if (pendingSchemaLoad) {
    return pendingSchemaLoad
  }

  const request = api<unknown>(SCHEMA_PATH)
    .then((raw) => {
      if (isSchemaDocument(raw)) {
        cachedSchema = raw
        return cachedSchema
      }

      return null
    })
    .catch(() => null)
    .finally(() => {
      if (pendingSchemaLoad === request) {
        pendingSchemaLoad = null
      }
    })

  pendingSchemaLoad = request
  return request
}

function formatPath(path: string): string {
  return path.length > 0 ? path : 'Root'
}

function joinPropertyPath(base: string, key: string): string {
  return base.length > 0 ? `${base}.${key}` : key
}

function joinIndexPath(base: string, index: number): string {
  return base.length > 0 ? `${base}[${index}]` : `[${index}]`
}

function resolveRef(root: JsonSchemaDocument, ref: string): JsonSchemaNode | null {
  if (!ref.startsWith('#/$defs/')) {
    return null
  }

  const defName = ref.slice('#/$defs/'.length)
  return root.$defs[defName] ?? null
}

function canonicalKey(value: unknown): string {
  if (value === null || typeof value !== 'object') {
    return JSON.stringify(value)
  }

  if (Array.isArray(value)) {
    return `[${value.map(canonicalKey).join(',')}]`
  }

  const entries = Object.entries(value as Record<string, unknown>).sort(([a], [b]) => a.localeCompare(b))
  return `{${entries.map(([k, v]) => `${JSON.stringify(k)}:${canonicalKey(v)}`).join(',')}}`
}

function deepEqual(a: unknown, b: unknown): boolean {
  if (Object.is(a, b)) {
    return true
  }

  if (typeof a !== typeof b || a === null || b === null) {
    return false
  }

  if (Array.isArray(a) || Array.isArray(b)) {
    if (!Array.isArray(a) || !Array.isArray(b) || a.length !== b.length) {
      return false
    }

    for (let i = 0; i < a.length; i += 1) {
      if (!deepEqual(a[i], b[i])) {
        return false
      }
    }

    return true
  }

  if (typeof a === 'object' && typeof b === 'object') {
    const aEntries = Object.entries(a as Record<string, unknown>)
    const bObj = b as Record<string, unknown>

    if (aEntries.length !== Object.keys(bObj).length) {
      return false
    }

    for (const [key, val] of aEntries) {
      if (!(key in bObj) || !deepEqual(val, bObj[key])) {
        return false
      }
    }

    return true
  }

  return false
}

function matchesSchemaType(value: unknown, expectedType: string): boolean {
  switch (expectedType) {
    case 'null':
      return value === null
    case 'boolean':
      return typeof value === 'boolean'
    case 'string':
      return typeof value === 'string'
    case 'number':
      return typeof value === 'number' && Number.isFinite(value)
    case 'integer':
      return typeof value === 'number' && Number.isInteger(value)
    case 'array':
      return Array.isArray(value)
    case 'object':
      return isPlainObject(value)
    default:
      return true
  }
}

function isValidUri(value: string): boolean {
  if (value.length === 0 || /\s/.test(value)) {
    return false
  }

  if (!/^[a-zA-Z][a-zA-Z0-9+.-]*:/.test(value)) {
    return false
  }

  try {
    const parsed = new URL(value)
    return parsed.protocol.length > 1
  } catch {
    return false
  }
}

function collectAllowedLiterals(root: JsonSchemaDocument, branches: readonly JsonSchemaNode[]): unknown[] | null {
  const literals: unknown[] = []

  for (const rawBranch of branches) {
    const branch = rawBranch.$ref ? resolveRef(root, rawBranch.$ref) : rawBranch

    if (!branch) {
      return null
    }

    if (branch.const !== undefined) {
      literals.push(branch.const)
      continue
    }

    if (Array.isArray(branch.enum)) {
      literals.push(...branch.enum)
      continue
    }

    return null
  }

  return literals
}

function branchMatchesValueType(root: JsonSchemaDocument, rawBranch: JsonSchemaNode, value: unknown): boolean {
  const branch = rawBranch.$ref ? resolveRef(root, rawBranch.$ref) : rawBranch

  if (!branch) {
    return false
  }

  if (branch.type !== undefined) {
    const types = Array.isArray(branch.type) ? branch.type : [branch.type]
    return types.some((t) => matchesSchemaType(value, t))
  }

  if (branch.properties || branch.required) {
    return isPlainObject(value)
  }

  if (branch.items) {
    return Array.isArray(value)
  }

  return false
}

function validateNode(
  root: JsonSchemaDocument,
  node: JsonSchemaNode,
  value: unknown,
  path: string,
  visitedRefs: ReadonlySet<string>,
): string | null {
  const label = formatPath(path)

  if (node.$ref) {
    if (visitedRefs.has(node.$ref)) {
      return null
    }

    const target = resolveRef(root, node.$ref)

    if (!target) {
      return `${label} references unknown schema definition "${node.$ref}".`
    }

    const nextVisited = new Set(visitedRefs)
    nextVisited.add(node.$ref)
    const refError = validateNode(root, target, value, path, nextVisited)

    if (refError) {
      return refError
    }
  }

  if (node.const !== undefined && !deepEqual(value, node.const)) {
    return `${label} must be ${JSON.stringify(node.const)}.`
  }

  if (node.enum && !node.enum.some((allowed) => deepEqual(value, allowed))) {
    return `${label} must be one of: ${node.enum.map((v) => JSON.stringify(v)).join(', ')}.`
  }

  if (node.type !== undefined) {
    const expectedTypes = Array.isArray(node.type) ? node.type : [node.type]

    if (!expectedTypes.some((expected) => matchesSchemaType(value, expected))) {
      const expectedText = expectedTypes.join(' or ')
      return `${label} must be of type ${expectedText}.`
    }
  }

  if (typeof value === 'string') {
    if (node.minLength !== undefined && value.length < node.minLength) {
      return `${label} must be at least ${node.minLength} character${node.minLength === 1 ? '' : 's'}.`
    }

    if (node.maxLength !== undefined && value.length > node.maxLength) {
      return `${label} must be at most ${node.maxLength} characters.`
    }

    if (node.pattern !== undefined) {
      const regex = new RegExp(node.pattern)

      if (!regex.test(value)) {
        return `${label} does not match required pattern ${node.pattern}.`
      }
    }

    if (node.format === 'uri' && !isValidUri(value)) {
      return `${label} must be a valid URI.`
    }
  }

  if (typeof value === 'number') {
    if (node.minimum !== undefined && value < node.minimum) {
      return `${label} must be at least ${node.minimum}.`
    }

    if (node.maximum !== undefined && value > node.maximum) {
      return `${label} must be at most ${node.maximum}.`
    }
  }

  if (Array.isArray(value)) {
    if (node.minItems !== undefined && value.length < node.minItems) {
      return `${label} must contain at least ${node.minItems} item${node.minItems === 1 ? '' : 's'}.`
    }

    if (node.maxItems !== undefined && value.length > node.maxItems) {
      return `${label} must contain at most ${node.maxItems} items.`
    }

    if (node.uniqueItems) {
      const seen = new Set<string>()

      for (let i = 0; i < value.length; i += 1) {
        const key = canonicalKey(value[i])

        if (seen.has(key)) {
          return `${joinIndexPath(path, i)} duplicates an earlier item.`
        }

        seen.add(key)
      }
    }

    if (node.items) {
      for (let i = 0; i < value.length; i += 1) {
        const itemError = validateNode(root, node.items, value[i], joinIndexPath(path, i), visitedRefs)

        if (itemError) {
          return itemError
        }
      }
    }
  }

  if (isPlainObject(value)) {
    if (node.required) {
      for (const reqKey of node.required) {
        if (!(reqKey in value) || value[reqKey] === undefined) {
          return `${joinPropertyPath(path, reqKey)} is required.`
        }
      }
    }

    const definedProps = node.properties ?? {}

    if (node.additionalProperties === false) {
      for (const key of Object.keys(value)) {
        if (!(key in definedProps)) {
          return `${joinPropertyPath(path, key)} is not an allowed property.`
        }
      }
    } else if (isPlainObject(node.additionalProperties)) {
      for (const key of Object.keys(value)) {
        if (!(key in definedProps)) {
          const extraError = validateNode(root, node.additionalProperties, value[key], joinPropertyPath(path, key), visitedRefs)

          if (extraError) {
            return extraError
          }
        }
      }
    }

    for (const [key, propSchema] of Object.entries(definedProps)) {
      if (key in value && value[key] !== undefined) {
        const propError = validateNode(root, propSchema, value[key], joinPropertyPath(path, key), visitedRefs)

        if (propError) {
          return propError
        }
      }
    }
  }

  if (node.not) {
    const notFailed = validateNode(root, node.not, value, path, visitedRefs)

    if (notFailed === null) {
      if (node.not.required && node.not.required.length > 0) {
        return `${label} cannot include ${node.not.required.map((k) => `"${k}"`).join(', ')}.`
      }

      return `${label} violates a disallowed schema constraint.`
    }
  }

  if (node.allOf) {
    for (const sub of node.allOf) {
      const subError = validateNode(root, sub, value, path, visitedRefs)

      if (subError) {
        return subError
      }
    }
  }

  if (node.anyOf) {
    const errors = node.anyOf.map((sub) => validateNode(root, sub, value, path, visitedRefs))

    if (!errors.some((err) => err === null)) {
      return errors[0] ?? `${label} does not match any allowed schema.`
    }
  }

  if (node.oneOf) {
    const branchErrors = node.oneOf.map((branch) => validateNode(root, branch, value, path, visitedRefs))
    const matchCount = branchErrors.filter((err) => err === null).length

    if (matchCount === 1) {
      return null
    }

    if (matchCount > 1) {
      return `${label} matches more than one allowed schema form.`
    }

    const allowedLiterals = collectAllowedLiterals(root, node.oneOf)

    if (allowedLiterals && allowedLiterals.length > 0) {
      return `${label} must be one of: ${allowedLiterals.map((v) => JSON.stringify(v)).join(', ')}.`
    }

    const matchingTypeIndices: number[] = []

    for (let i = 0; i < node.oneOf.length; i += 1) {
      if (branchMatchesValueType(root, node.oneOf[i]!, value)) {
        matchingTypeIndices.push(i)
      }
    }

    if (matchingTypeIndices.length === 1) {
      const idx = matchingTypeIndices[0]!
      return branchErrors[idx] ?? `${label} does not match the required schema.`
    }

    const notViolation = branchErrors.find((err) => err !== null && err.includes('cannot include'))

    if (notViolation) {
      return notViolation
    }

    const firstError = branchErrors.find((err) => err !== null)
    return firstError ?? `${label} does not match any allowed schema form.`
  }

  return null
}

/**
 * Validates `value` against one `$defs` entry in `kanbanshift.schema.json`.
 * Returns `null` when valid, or a human-readable JSON-path error message.
 */
export function validateAgainstSchemaDef(
  schema: JsonSchemaDocument,
  defName: ManifestSchemaDefName,
  value: unknown,
  rootPath = '',
): string | null {
  const def = schema.$defs[defName]

  if (!def) {
    return null
  }

  return validateNode(schema, def, value, rootPath, new Set())
}

/**
 * Validates `Verification JSON` editor payload against `$defs.verificationManifest`,
 * accounting for UI-only `approved` flag and nullable `cwd` while still rejecting unknown fields.
 */
export function validateVerificationEditorWithSchema(parsed: unknown, schema: JsonSchemaDocument): string | null {
  if (!isPlainObject(parsed)) {
    return validateAgainstSchemaDef(schema, 'verificationManifest', parsed)
  }

  const adaptedRoot: Record<string, unknown> = { ...parsed }

  if (Array.isArray(parsed.commands)) {
    const adaptedCommands: unknown[] = []

    for (let i = 0; i < parsed.commands.length; i += 1) {
      const item = parsed.commands[i]

      if (!isPlainObject(item)) {
        adaptedCommands.push(item)
        continue
      }

      if (item.approved !== undefined && typeof item.approved !== 'boolean') {
        return `commands[${i}].approved must be of type boolean.`
      }

      const nextItem: Record<string, unknown> = {}

      for (const [key, val] of Object.entries(item)) {
        if (key === 'approved') {
          continue
        }

        if (key === 'cwd' && val === null) {
          continue
        }

        nextItem[key] = val
      }

      adaptedCommands.push(nextItem)
    }

    adaptedRoot.commands = adaptedCommands
  }

  return validateAgainstSchemaDef(schema, 'verificationManifest', adaptedRoot)
}

/**
 * Validates `Hooks JSON` editor payload against `$defs.hooksManifest`,
 * translating editor `body` -> `command` and optional `global` flag while rejecting unknown fields.
 */
export function validateHooksEditorWithSchema(parsed: unknown, schema: JsonSchemaDocument): string | null {
  if (!isPlainObject(parsed)) {
    return validateAgainstSchemaDef(schema, 'hooksManifest', parsed)
  }

  const adaptedRoot: Record<string, unknown> = { ...parsed }

  const usedBodyIndices = new Set<number>()

  if (Array.isArray(parsed.hooks)) {
    const adaptedHooks: unknown[] = []

    for (let i = 0; i < parsed.hooks.length; i += 1) {
      const item = parsed.hooks[i]

      if (!isPlainObject(item)) {
        adaptedHooks.push(item)
        continue
      }

      if (item.global !== undefined && typeof item.global !== 'boolean') {
        return `hooks[${i}].global must be of type boolean.`
      }

      const nextItem: Record<string, unknown> = {}

      for (const [key, val] of Object.entries(item)) {
        if (key === 'global') {
          continue
        }

        if (key === 'body' && !('command' in item)) {
          usedBodyIndices.add(i)
          nextItem.command = val
          continue
        }

        nextItem[key] = val
      }

      if (!('event' in nextItem) || nextItem.event === undefined) {
        nextItem.event = 'BeforeStepStart'
      }

      adaptedHooks.push(nextItem)
    }

    adaptedRoot.hooks = adaptedHooks
  }

  const hookError = validateAgainstSchemaDef(schema, 'hooksManifest', adaptedRoot)

  if (hookError) {
    let formatted = hookError

    for (const idx of usedBodyIndices) {
      formatted = formatted.replace(`hooks[${idx}].command`, `hooks[${idx}].body`)
    }

    return formatted
  }

  return null
}

/**
 * Validates `Tools & permissions JSON` editor payload against both `$defs.permissionsManifest`
 * and `$defs.mcpManifest`, rejecting unknown properties and invalid patterns/URIs.
 */
export function validateToolsPermissionsEditorWithSchema(parsed: unknown, schema: JsonSchemaDocument): string | null {
  if (!isPlainObject(parsed)) {
    return 'Root value must be a JSON object with "rules" and "mcpTools" arrays.'
  }

  for (const key of Object.keys(parsed)) {
    if (key !== 'rules' && key !== 'mcpTools') {
      return `${key} is not an allowed property.`
    }
  }

  const permissionsError = validateAgainstSchemaDef(schema, 'permissionsManifest', { rules: parsed.rules })

  if (permissionsError) {
    return permissionsError
  }

  if (!Array.isArray(parsed.mcpTools)) {
    return 'mcpTools must be of type array.'
  }

  const usedBodyIndices = new Set<number>()
  const adaptedTools: unknown[] = []

  for (let i = 0; i < parsed.mcpTools.length; i += 1) {
    const item = parsed.mcpTools[i]

    if (!isPlainObject(item)) {
      adaptedTools.push(item)
      continue
    }

    const nextItem: Record<string, unknown> = {}

    for (const [key, val] of Object.entries(item)) {
      if (key === 'body' && !('definition' in item)) {
        usedBodyIndices.add(i)
        nextItem.definition = val
        continue
      }

      nextItem[key] = val
    }

    adaptedTools.push(nextItem)
  }

  const mcpError = validateAgainstSchemaDef(schema, 'mcpManifest', { tools: adaptedTools })

  if (mcpError) {
    let formatted = mcpError.replace(/^tools(\[|\b)/, 'mcpTools$1')

    for (const idx of usedBodyIndices) {
      formatted = formatted.replace(`mcpTools[${idx}].definition`, `mcpTools[${idx}].body`)
    }

    return formatted
  }

  return null
}

function splitScopeTokens(raw: string): string | string[] {
  const trimmed = raw.trim()

  if (trimmed === '*') {
    return '*'
  }

  return trimmed
    .split(',')
    .map((part) => part.trim())
    .filter((part) => part.length > 0)
}

/**
 * Validates `Skills JSON` editor payload against `$defs.skillFrontmatter` for every skill's
 * name, step scope, provider scope, and unknown properties.
 */
export function validateSkillsEditorWithSchema(parsed: unknown, schema: JsonSchemaDocument): string | null {
  if (!isPlainObject(parsed)) {
    return 'Root value must be a JSON object with a "skills" array.'
  }

  for (const key of Object.keys(parsed)) {
    if (key !== 'skills') {
      return `${key} is not an allowed property.`
    }
  }

  if (!Array.isArray(parsed.skills)) {
    return 'skills must be of type array.'
  }

  if (parsed.skills.length > MAX_SKILL_ENTRIES) {
    return `skills must contain at most ${MAX_SKILL_ENTRIES} items.`
  }

  for (let i = 0; i < parsed.skills.length; i += 1) {
    const item = parsed.skills[i]
    const prefix = `skills[${i}]`

    if (!isPlainObject(item)) {
      return `${prefix} must be of type object.`
    }

    if (typeof item.name !== 'string' || item.name.trim().length === 0) {
      return `${prefix}.name is required.`
    }

    if (typeof item.body !== 'string' || item.body.trim().length === 0) {
      return `${prefix}.body must be a non-empty string.`
    }

    if (item.body.length > MAX_SKILL_BODY_LENGTH) {
      return `${prefix}.body must be at most ${MAX_SKILL_BODY_LENGTH} characters.`
    }

    if (item.global !== undefined && typeof item.global !== 'boolean') {
      return `${prefix}.global must be of type boolean.`
    }

    const frontmatter: Record<string, unknown> = {}

    for (const [key, val] of Object.entries(item)) {
      if (key === 'body' || key === 'global') {
        continue
      }

      if (key === 'step') {
        frontmatter.steps = typeof val === 'string' ? splitScopeTokens(val) : val
        continue
      }

      if (key === 'provider') {
        frontmatter.providers = typeof val === 'string' ? splitScopeTokens(val) : val
        continue
      }

      frontmatter[key] = val
    }

    const frontmatterError = validateAgainstSchemaDef(schema, 'skillFrontmatter', frontmatter, prefix)

    if (frontmatterError) {
      return frontmatterError
        .replace(`${prefix}.steps[0]`, `${prefix}.step`)
        .replace(`${prefix}.providers[0]`, `${prefix}.provider`)
        .replace(`${prefix}.steps`, `${prefix}.step`)
        .replace(`${prefix}.providers`, `${prefix}.provider`)
    }
  }

  return null
}
