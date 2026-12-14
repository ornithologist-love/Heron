import { markdownEditor } from '../../markdown-editor/src/client/index.tsx'
import { CrepeEditor } from '../../markdown-editor/src/client/crepe-chunk.tsx'
import { TextEditor as DockingTextEditor } from '../src/client/TextEditor.tsx'
import type { FileViewerProps } from '../src/client/service.ts'

const syncMarkdownEditor = { ...markdownEditor, surface: (props: Parameters<NonNullable<typeof markdownEditor.surface>>[0]) => <CrepeEditor {...props} /> }

export function TextEditor(props: FileViewerProps) {
  return <DockingTextEditor {...props} textEditor={props.viewerId === 'markdown' ? syncMarkdownEditor : undefined} />
}

/** Supply the empty geometry jsdom omits for both new and cloned ranges. */
export function stubMarkdownRangeLayout(): () => void {
  const prototype = Range.prototype
  const layout = {
    getClientRects: { configurable: true, value: () => [] },
    getBoundingClientRect: { configurable: true, value: () => new DOMRect() },
  }
  const missing = Object.entries(layout).filter(([key]) => !(key in prototype))
  Object.defineProperties(prototype, Object.fromEntries(missing))
  return () => {
    for (const [key] of missing) Reflect.deleteProperty(prototype, key)
  }
}
