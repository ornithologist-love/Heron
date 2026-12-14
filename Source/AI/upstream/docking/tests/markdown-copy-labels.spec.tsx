/** Fenced code in the rendered Markdown editor uses the host's locale. */
// @vitest-environment jsdom
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { act } from 'react-dom/test-utils'
import { renderRoot, setupReactAct } from './test-utils.ts'
import { createElement } from 'react'
import { stubMarkdownRangeLayout, TextEditor } from './markdown-editor-fixture.tsx'
import { createSidebarStore } from '../src/client/state.ts'
import { attachLocale } from '../src/client/locales.ts'
import type { FileViewerProps } from '../src/client/service.ts'

/** Minimal structural fake of the DSH LocaleService face the sidebar uses. */
class FakeLocale {
  active: string = 'zh'
  getSnapshot(): { active: string } {
    return { active: this.active }
  }
  subscribe(_fn: () => void): () => void {
    return () => {}
  }
  register(_ns: string, _locale: string, _dict: Record<string, string>): () => void {
    return () => {}
  }
}

setupReactAct()
beforeAll(stubMarkdownRangeLayout)

const CTX = { get: () => undefined } as unknown as Parameters<typeof TextEditor>[0]['ctx']

/** A markdown source with one fenced code block (the copy-button surface). */
const MD_WITH_FENCE = '```ts\nconst a = 1\n```'

function viewerProps(overrides: Partial<FileViewerProps> = {}): FileViewerProps {
  return {
    ctx: CTX,
    store: createSidebarStore(),
    scope: { sessionId: 's1', cwd: '/p' },
    path: '/p/a/README.md',
    title: 'README.md',
    viewerId: 'markdown',
    content: MD_WITH_FENCE,
    ...overrides,
  }
}

beforeEach(() => {
  // Milkdown mounts a code card only after the block enters the viewport.
  vi.stubGlobal('IntersectionObserver', class {
    constructor(private readonly onVisibility: (entries: { target: Element; isIntersecting: boolean }[]) => void) {}
    observe(target: Element): void {
      queueMicrotask(() => this.onVisibility([{ target, isIntersecting: true }]))
    }
    unobserve(): void {}
    disconnect(): void {}
  })
})

afterEach(() => {
  attachLocale(undefined)
  vi.unstubAllGlobals()
})

describe('rendered code block copy labels', () => {
  it('renders the fence copy button with the zh dictionary label by default', async () => {
    const locale = new FakeLocale()
    locale.active = 'zh'
    attachLocale(locale)
    await assertCopyLabel('复制', 'Copy')
  })

  it('uses Copy when the attached locale service is English', async () => {
    const locale = new FakeLocale()
    locale.active = 'en'
    attachLocale(locale)
    await assertCopyLabel('Copy', '复制')
  })
})

async function assertCopyLabel(expected: string, unwanted: string): Promise<void> {
  const view = renderRoot(createElement(TextEditor, viewerProps()))
  try {
    await act(async () => {
      await vi.waitFor(() => {
        const labels = [...view.container.querySelectorAll('button')].map(button => button.textContent?.trim())
        expect(labels).toContain(expected)
        expect(labels).not.toContain(unwanted)
      })
    })
  } finally {
    await act(async () => { view.unmount() })
  }
}
