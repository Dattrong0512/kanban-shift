import { registerCustomTheme } from '@pierre/diffs'

/** Code colors, as in Visual Studio. The library needs plain values, not CSS variables. `contrast.test.ts` checks them on every diff background. */
export const CODE_COLORS = {
  light: {
    background: '#FFFFFF',
    text: '#0F0F0E',
    keyword: '#0000E0',
    type: '#12556A',
    method: '#5F430F',
    string: '#9A1010',
    comment: '#085A10',
    number: '#075A43',
    name: '#0A4A85',
    tag: '#9A1010',
  },
  dark: {
    background: '#1E1E1E',
    text: '#F5F5F4',
    keyword: '#85C6F7',
    type: '#4EC9B0',
    method: '#DCDCAA',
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
  type: [
    'entity.name.type',
    'entity.name.class',
    'entity.name.namespace',
    'entity.other.inherited-class',
    'entity.other.attribute-name.class.css',
    'entity.other.attribute-name.id.css',
    'support.type',
    'support.class',
  ],
  method: ['entity.name.function', 'support.function', 'meta.function-call.generic'],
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
      settings: (Object.keys(SCOPES) as CodeColor[]).map((color) => ({ scope: SCOPES[color], settings: { foreground: colors[color] } })),
    }),
  )
}
