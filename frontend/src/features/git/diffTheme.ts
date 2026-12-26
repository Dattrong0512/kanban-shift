import { registerCustomTheme } from '@pierre/diffs'

/** Code colors, close to Visual Studio. Functions and components have a color of their own and are bold, so they stand out. The library needs plain values, not CSS variables. `contrast.test.ts` checks them on every diff background. */
export const CODE_COLORS = {
  light: {
    background: '#FFFFFF',
    text: '#171717',
    keyword: '#0000E0',
    type: '#00596B',
    method: '#6A1FB0',
    component: '#9C0060',
    string: '#9A1010',
    comment: '#085A10',
    number: '#075A43',
    name: '#0A4A85',
    tag: '#7A3300',
  },
  dark: {
    background: '#171717',
    text: '#EDEDED',
    keyword: '#85C6F7',
    type: '#4EC9B0',
    method: '#FFD866',
    component: '#FF9BD2',
    string: '#E8B196',
    comment: '#8FC37F',
    number: '#B5CEA8',
    name: '#9CDCFE',
    tag: '#85C6F7',
  },
} as const

type CodeColor = Exclude<keyof typeof CODE_COLORS.light, 'background'>

/** Which parts of the code have which color. */
const SCOPES: Readonly<Record<CodeColor, string[]>> = {
  comment: ['comment', 'punctuation.definition.comment'],
  string: ['string', 'punctuation.definition.string', 'constant.character.escape', 'markup.inline.raw'],
  number: ['constant.numeric', 'keyword.other.unit', 'support.constant.property-value', 'support.constant.color'],
  keyword: [
    'keyword',
    'storage',
    'constant.language',
    'variable.language',
    'support.type.primitive',
    'support.type.builtin',
    'entity.name.section',
    'markup.heading',
    'keyword.operator.new',
    'keyword.operator.expression',
    'keyword.operator.logical.python',
  ],
  component: ['support.class.component', 'entity.name.type.class', 'entity.name.class', 'entity.name.type.struct', 'entity.name.type.interface', 'entity.name.type.record'],
  type: [
    'entity.name.type',
    'entity.name.namespace',
    'entity.other.inherited-class',
    'entity.other.attribute-name.class.css',
    'entity.other.attribute-name.id.css',
    'support.type',
    'support.class',
  ],
  method: ['entity.name.function', 'support.function', 'meta.function-call.generic', 'meta.definition.method entity.name.function'],
  name: [
    'variable.parameter',
    'variable.other',
    'variable.object.property',
    'meta.object-literal.key',
    'support.type.property-name',
    'support.variable.property',
    'entity.other.attribute-name',
    'entity.name.tag.yaml',
  ],
  tag: ['entity.name.tag'],
  text: ['keyword.operator', 'punctuation', 'meta.brace', 'storage.type.function.arrow'],
}

const BOLD: ReadonlySet<CodeColor> = new Set(['method', 'component'])

/** Both are always applied; `color-scheme` picks one, so switching the theme needs no new coloring. */
export const DIFF_THEMES = { light: 'kanbanshift-light', dark: 'kanbanshift-dark' } as const

for (const type of ['light', 'dark'] as const) {
  const colors = CODE_COLORS[type]
  registerCustomTheme(DIFF_THEMES[type], () =>
    Promise.resolve({
      name: DIFF_THEMES[type],
      type,
      fg: colors.text,
      bg: colors.background,
      colors: { 'editor.foreground': colors.text, 'editor.background': colors.background },
      settings: (Object.keys(SCOPES) as CodeColor[]).map((color) => ({
        scope: SCOPES[color],
        settings: { foreground: colors[color], ...(BOLD.has(color) ? { fontStyle: 'bold' } : {}) },
      })),
    }),
  )
}
