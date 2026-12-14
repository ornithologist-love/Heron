import { HighlightStyle, syntaxHighlighting } from '@codemirror/language'
import type { Extension } from '@codemirror/state'
import { EditorView } from '@codemirror/view'
import { tags as t } from '@lezer/highlight'

/**
 * CodeMirror theme for Crepe fenced code blocks, bound to the host theme.
 *
 * The host paints code through its own token sheets: surfaces use
 * `--dsw-alias-markdown-code-*` and syntax runs use the `--shiki-*` custom
 * properties that `ui-theme/src/styles/shiki.css` defines for light and dark.
 * Reading those properties keeps one palette for every code surface, so a
 * fenced block here matches a `CodeBlock` in a chat message.
 */
const highlightStyle = HighlightStyle.define([
  { tag: [t.keyword, t.controlKeyword, t.moduleKeyword, t.operatorKeyword, t.typeOperator], color: 'var(--shiki-token-keyword)' },
  { tag: [t.string, t.special(t.string), t.regexp, t.escape], color: 'var(--shiki-token-string)' },
  { tag: [t.comment, t.lineComment, t.blockComment, t.docComment], color: 'var(--shiki-token-comment)', fontStyle: 'italic' },
  { tag: [t.number, t.integer, t.float, t.bool, t.null, t.atom, t.unit], color: 'var(--shiki-token-constant)' },
  { tag: [t.function(t.variableName), t.function(t.propertyName), t.macroName], color: 'var(--shiki-token-function)' },
  { tag: [t.typeName, t.className, t.namespace], color: 'var(--shiki-token-function)' },
  { tag: [t.variableName, t.definition(t.variableName), t.labelName], color: 'var(--shiki-token-parameter)' },
  { tag: [t.propertyName, t.attributeName, t.attributeValue], color: 'var(--shiki-token-parameter)' },
  { tag: [t.tagName, t.standard(t.tagName)], color: 'var(--shiki-token-keyword)' },
  { tag: [t.operator, t.compareOperator, t.arithmeticOperator, t.logicOperator, t.derefOperator], color: 'var(--shiki-token-punctuation)' },
  { tag: [t.punctuation, t.separator, t.bracket, t.squareBracket, t.paren, t.brace, t.angleBracket], color: 'var(--shiki-token-punctuation)' },
  { tag: [t.meta, t.processingInstruction, t.annotation], color: 'var(--shiki-token-comment)' },
  { tag: [t.link, t.url], color: 'var(--shiki-token-link)', textDecoration: 'underline' },
  { tag: [t.heading, t.strong], fontWeight: 'bold' },
  { tag: [t.emphasis], fontStyle: 'italic' },
  { tag: [t.strikethrough], textDecoration: 'line-through' },
  { tag: [t.invalid], color: 'var(--dsw-alias-state-error-primary)' },
])

/**
 * Editor chrome bound to the host tokens. Selection and caret read the theme's
 * aliases, and the surface stays transparent so the block's own background
 * (`--dsw-alias-markdown-code-block`) shows through.
 */
const editorChrome = EditorView.theme({
  '&': {
    backgroundColor: 'transparent',
    color: 'var(--dsw-alias-label-primary)',
    fontFamily: 'var(--ds-font-family-code)',
  },
  '.cm-content': {
    caretColor: 'var(--dsw-alias-label-primary)',
    fontFamily: 'var(--ds-font-family-code)',
  },
  '.cm-cursor, .cm-dropCursor': {
    borderLeftColor: 'var(--dsw-alias-label-primary)',
  },
  // The focused CodeMirror base theme targets the selection layer through the scroller.
  '&.cm-editor .cm-selectionBackground, &.cm-editor.cm-focused > .cm-scroller > .cm-selectionLayer .cm-selectionBackground': {
    backgroundColor: 'var(--crepe-color-selected)',
  },
  '.cm-activeLine': {
    backgroundColor: 'transparent',
  },
  '.cm-gutters': {
    backgroundColor: 'transparent',
    color: 'var(--dsw-alias-label-tertiary)',
    border: 'none',
  },
  '.cm-activeLineGutter': {
    backgroundColor: 'transparent',
    color: 'var(--dsw-alias-label-secondary)',
  },
  '.cm-panels': {
    backgroundColor: 'var(--dsw-alias-markdown-code-block-banner)',
    color: 'var(--dsw-alias-label-primary)',
  },
  '.cm-tooltip': {
    backgroundColor: 'var(--dsw-specific-menu)',
    color: 'var(--dsw-alias-label-primary)',
    border: 'none',
    boxShadow: 'var(--dsw-elevation-panel)',
  },
}, { dark: true })

/**
 * The CodeMirror extension Crepe's code-mirror feature installs for fenced
 * blocks: host-token syntax colors plus matching editor chrome.
 */
export const HERON_CODE_THEME: Extension = [editorChrome, syntaxHighlighting(highlightStyle)]
