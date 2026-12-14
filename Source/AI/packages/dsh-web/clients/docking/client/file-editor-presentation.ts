import type { Extension } from '@codemirror/state'
import type { MarkdownText } from '@deepseek-ai/dsh-client-ui-primitives'
import type { ComponentProps, ReactNode } from 'react'
import type { t } from './locales.ts'

/** Values from the same CodeMirror instance that owns the document. */
export interface FileEditorCodeMirror {
  StateEffect: typeof import('@codemirror/state').StateEffect
  StateField: typeof import('@codemirror/state').StateField
  Decoration: typeof import('@codemirror/view').Decoration
  EditorView: typeof import('@codemirror/view').EditorView
  ViewPlugin: typeof import('@codemirror/view').ViewPlugin
  WidgetType: typeof import('@codemirror/view').WidgetType
  syntaxTree: typeof import('@codemirror/language').syntaxTree
  markdownLanguage: () => Extension
}

export type MarkdownEditorBlock = 'table' | 'mermaid' | 'math' | 'image' | 'html' | 'code'

/** The plain and Mermaid readers shared with task notes and diffs. */
export interface FileMarkdownRendering {
  rewriteLinks: (text: string) => string
  resolveMedia: (src: string) => string
  textProps: (text: string) => ComponentProps<typeof MarkdownText>
  renderMermaid: (text: string) => ReactNode
  /**
   * Render one diagram source to sanitized SVG markup, for a host that paints
   * the diagram into a DOM node it owns instead of mounting a React subtree.
   * Such a host re-serializes whatever it is handed, which would erase a
   * mounted React tree, so it needs the markup itself.
   * @param code - one fenced block body.
   * @param dark - whether the diagram renders for the dark scheme.
   * @returns the sanitized SVG, or '' when the diagram is rejected.
   */
  renderMermaidSvg: (code: string, dark: boolean) => Promise<string>
  hasMermaid: (text: string) => boolean
  openFile: (destination: string, options?: { line?: number }) => void
  fences: MarkdownFenceSyntax
}

export interface MarkdownFenceSyntax {
  open: RegExp
  close: RegExp
  info: (rest: string, fence: string) => string | null
}

/** Props passed to a custom WYSIWYG / rendered-mode editor surface. */
export interface FileEditorSurfaceProps {
  value: string
  dark: boolean
  visible: boolean
  copyLabel: string
  rendering: FileMarkdownRendering
  onChange: (next: string) => void
  onSave: () => void
  onFind: () => void
}

/** An alternate presentation of the shared file draft. */
export interface FileEditorPresentation {
  language?: (codeMirror: FileEditorCodeMirror) => Extension
  labels: (translate: typeof t) => { preview: string; edit: string }
  extension?: (codeMirror: FileEditorCodeMirror, rendering: FileMarkdownRendering, translate: typeof t) => Extension
  surface?: (props: FileEditorSurfaceProps) => ReactNode
}
