/**
 * File display boundary: Markdown uses the editable surface and HTML in
 * the changes pane stays source text.
 */
// @vitest-environment jsdom
// @vitest-environment-options {"url":"http://localhost/"}
import { describe, expect, it } from 'vitest'
import { createElement } from 'react'
import './browser-globals.ts'
import type { Context } from '../src/context-types.ts'
import { DiffPane } from '../src/client/changes/DiffPane.tsx'
import { createSidebarStore } from '../src/client/state.ts'
import { TextEditor } from './markdown-editor-fixture.tsx'
import { renderRoot, setupReactAct } from './test-utils.ts'

setupReactAct()

const ctx = {} as Context
const scope = { sessionId: 'mock', cwd: '/mock' }

describe('file display boundary', () => {
  it('renders Markdown in the editable surface without an iframe', () => {
    const mounted = renderRoot(createElement(TextEditor, {
      ctx,
      scope,
      store: createSidebarStore(),
      viewerId: 'markdown',
      path: '/mock/readme.md',
      title: 'readme.md',
      content: '# Example heading',
    }))
    try {
      expect(mounted.container.querySelector('.heron-crepe-host')).not.toBeNull()
      expect(mounted.container.querySelector('iframe')).toBeNull()
    } finally {
      mounted.unmount()
    }
  })

  it('shows an HTML read as literal source in the changes pane', () => {
    const path = '/mock/example.html'
    const source = '<main>Example text</main>'
    const mounted = renderRoot(createElement(DiffPane, {
      ctx,
      scope,
      target: {
        kind: 'op',
        path,
        op: { callId: 'mock-read', kind: 'read', path, time: 0, running: false, isError: false, read: `<content>1: ${source}</content>` },
      },
      height: 300,
      onHeightCommit: () => {},
      onClose: () => {},
      onExpand: () => {},
    }))
    try {
      expect(mounted.container.textContent).toContain(source)
      expect(mounted.container.querySelector('iframe, main')).toBeNull()
    } finally {
      mounted.unmount()
    }
  })
})
