/**
 * Source navigation is one-shot. Switching modes or reloading cannot replay a
 * consumed line, while a new reference still lands and flashes its source span.
 */
// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createElement } from 'react'
import { act } from 'react-dom/test-utils'
import { EditorView } from '@codemirror/view'
import type { TransactionSpec } from '@codemirror/state'
import { renderRoot, setupReactAct } from './test-utils.ts'
import type { Context } from '../src/context-types.ts'
import { EditorHost } from '../src/client/EditorHost.tsx'
import { TextEditor } from './markdown-editor-fixture.tsx'
import { createBetterSidebarService } from '../src/client/service.ts'
import { quoteFlashEffect } from '../src/client/quote-flash.ts'
import { allLeaves, createSidebarStore, type SidebarStore, type SidebarTab } from '../src/client/state.ts'

setupReactAct()

const fsRead = vi.fn()
vi.mock('../src/client/api.ts', () => ({
  api: {
    fsRead: (...args: unknown[]) => fsRead(...args),
    mediaUrl: () => '',
  },
}))

const SESSION = 'line-nav-session'
const BODY = '# title\n\nfirst\n\nsecond\n'

/** fsRead call count: the "did a reload remount the viewer" evidence. */
function reads(): number {
  return fsRead.mock.calls.length
}

/** Let the initial load (and any reload it triggers) settle. */
async function settle(): Promise<void> {
  for (let index = 0; index < 4; index += 1) {
    await act(async () => { await Promise.resolve() })
  }
}

interface Harness {
  ctx: Context
  store: SidebarStore
  /** The editor tab for `path`, carrying `line` when the reference named one. */
  tabOf: (path: string, line?: number) => SidebarTab
}

/** One sidebar service + store with the REAL text editor behind `markdown`. */
function harness(): Harness {
  const store = createSidebarStore()
  const service = createBetterSidebarService(store)
  service.registerTab({ id: 'editor', title: 'Editor', dedupeKey: (tab) => tab.path, component: () => null })
  service.registerFileViewer({
    id: 'markdown',
    exts: ['md'],
    priority: 0,
    fetchStrategy: 'fsRead',
    component: TextEditor,
  })
  store.setSession(SESSION)
  const ctx = {
    betterSidebar: service,
    sessions: { list: { subscribe: () => () => {}, getSnapshot: () => ({ byId: { [SESSION]: { cwd: '/tmp' } } }) } },
    get: (name: string) => name === 'betterSidebar' ? service : undefined,
  } as unknown as Context
  return {
    ctx,
    store,
    tabOf: (path, line): SidebarTab => {
      ctx.betterSidebar.openTab({ type: 'editor', title: path.split('/').pop()!, path, id: `editor:${path}` })
      const tab = allLeaves(store.getSnapshot().state!.panels.right.tree).flatMap(leaf => leaf.tabs)
        .find(item => item.path === path)!
      return line === undefined ? tab : { ...tab, line }
    },
  }
}

function mount(ctx: Context, tab: SidebarTab, store: SidebarStore): ReturnType<typeof renderRoot> {
  return renderRoot(createElement(EditorHost, {
    ctx,
    store,
    scope: { sessionId: SESSION, cwd: '/tmp' },
    tab,
    visible: true,
    expanded: [],
    revealed: [],
    onToggleDir: () => {},
    onReferenceFile: () => {},
  }))
}

function inSourceMode(container: HTMLElement): boolean {
  return modeButton(container, 'Raw').classList.length > modeButton(container, 'Render').classList.length
}

function modeButton(container: HTMLElement, label: string): HTMLButtonElement {
  return Array.from(container.querySelectorAll('button'))
    .find(button => button.textContent === label)!
}

function click(button: HTMLButtonElement): void {
  act(() => { button.dispatchEvent(new MouseEvent('click', { bubbles: true })) })
}

beforeEach(() => {
  fsRead.mockReset()
  fsRead.mockResolvedValue({ kind: 'text', content: BODY, truncated: false })
})

describe('a referenced line does not own the file mode (#826)', () => {
  it('a Markdown reference opens in source and can return to rendered mode', async () => {
    const { ctx, store, tabOf } = harness()
    const view = mount(ctx, tabOf('/tmp/readme.md', 3), store)
    try {
      await settle()
      expect(reads()).toBe(1)
      // The reference asked for source, so the file lands in the editor.
      expect(inSourceMode(view.container)).toBe(true)

      // Returning to rendered Markdown keeps the existing document loaded.
      click(modeButton(view.container, 'Render'))
      await settle()
      expect(reads()).toBe(1)

      expect(inSourceMode(view.container)).toBe(false)
    } finally {
      view.unmount()
    }
  })

  it('an explicit refresh does not reopen source mode after a spent reference', async () => {
    const { ctx, store, tabOf } = harness()
    const view = mount(ctx, tabOf('/tmp/readme.md', 3), store)
    try {
      await settle()
      expect(inSourceMode(view.container)).toBe(true)
      click(modeButton(view.container, 'Render'))
      await settle()

      const refresh = view.container.querySelector<HTMLButtonElement>(
        'button[aria-label="Refresh"], button[aria-label="刷新"]',
      )!
      click(refresh)
      await settle()
      expect(reads()).toBe(2)

      expect(inSourceMode(view.container)).toBe(false)
    } finally {
      view.unmount()
    }
  })

  it('a new line on the same open file reopens source mode', async () => {
    const { ctx, store, tabOf } = harness()
    const view = mount(ctx, tabOf('/tmp/readme.md', 3), store)
    try {
      await settle()
      expect(inSourceMode(view.container)).toBe(true)
      click(modeButton(view.container, 'Render'))
      await settle()
      expect(inSourceMode(view.container)).toBe(false)

      // The same tab navigated to another line of the same file.
      view.rerender(createElement(EditorHost, {
        ctx,
        store,
        scope: { sessionId: SESSION, cwd: '/tmp' },
        tab: { ...tabOf('/tmp/readme.md', 5), line: 5 },
        visible: true,
        expanded: [],
        revealed: [],
        onToggleDir: () => {},
        onReferenceFile: () => {},
      }))
      await settle()

      expect(inSourceMode(view.container)).toBe(true)
    } finally {
      view.unmount()
    }
  })
})
describe('a spent line must not ride along to the next file', () => {
  it('an in-place path switch drops it (updateTab retargets the record)', async () => {
    // The reader types another path into the same window (merged mode): the
    // record keeps its identity and takes the new path, but the landing line
    // belonged to the navigation that delivered the PREVIOUS file. Keeping it
    // sent the new file to line 3 — and, being markdown, forced it into the
    // editor, which is the same "stuck in edit mode" the reload bug produced.
    const { ctx, store, tabOf } = harness()
    const tab = tabOf('/tmp/a.md', 3)
    const view = mount(ctx, tab, store)
    const host = (next: SidebarTab): ReturnType<typeof createElement> => createElement(EditorHost, {
      ctx,
      store,
      scope: { sessionId: SESSION, cwd: '/tmp' },
      tab: next,
      visible: true,
      expanded: [],
      revealed: [],
      onToggleDir: () => {},
      onReferenceFile: () => {},
    })
    try {
      await settle()
      expect(inSourceMode(view.container)).toBe(true)

      // The real retarget path (`EditorHost.openFile` merged mode / a rename),
      // then the tab the store actually holds after it.
      ctx.betterSidebar.updateTab(tab.id, { path: '/tmp/b.md', title: 'b.md' }, SESSION)
      const retargeted = allLeaves(store.getSnapshot().state!.panels.right.tree).flatMap(leaf => leaf.tabs)
        .find(item => item.id === tab.id)!
      expect(retargeted.line).toBeUndefined()

      view.rerender(host(retargeted))
      await settle()

      expect(inSourceMode(view.container)).toBe(false)
    } finally {
      view.unmount()
    }
  })
})

/** Landings (selection dispatches) and quote flashes the editor applied. */
const landings: number[] = []
const flashes: { from: number; to: number }[] = []
const originalDispatch = EditorView.prototype.dispatch

describe('clicking the same chip twice lands and flashes both times', () => {
  beforeEach(() => {
    landings.length = 0
    flashes.length = 0
    vi.spyOn(EditorView.prototype, 'dispatch').mockImplementation(function (
      this: EditorView,
      transaction: TransactionSpec,
    ) {
      const spec = transaction as { selection?: { anchor?: number }; effects?: unknown }
      if (spec.selection?.anchor !== undefined) landings.push(spec.selection.anchor)
      const effects = Array.isArray(spec.effects) ? spec.effects : spec.effects === undefined ? [] : [spec.effects]
      for (const effect of effects as { is?: (type: unknown) => boolean; value?: unknown }[]) {
        if (effect?.is?.(quoteFlashEffect) === true) flashes.push(effect.value as { from: number; to: number })
      }
      return originalDispatch.call(this, transaction)
    })
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('a second click on the same lines navigates and flashes again', async () => {
    const { ctx, store, tabOf } = harness()
    const scope = { sessionId: SESSION, cwd: '/tmp' }
    const host = (tab: SidebarTab): ReturnType<typeof createElement> => createElement(EditorHost, {
      ctx,
      store,
      scope,
      tab,
      visible: true,
      expanded: [],
      revealed: [],
      onToggleDir: () => {},
      onReferenceFile: () => {},
    })
    // Chip click #1: the open arms the quoted range BEFORE the tab renders.
    ctx.betterSidebar.openFile(scope, '/tmp/readme.md', undefined, { line: 3, lineEnd: 5 })
    const tab = tabOf('/tmp/readme.md', 3)
    const view = mount(ctx, tab, store)
    try {
      await settle()
      expect(inSourceMode(view.container)).toBe(true)
      expect(landings).toHaveLength(1)
      expect(flashes).toHaveLength(1)

      // Leave the editor so the second landing is observable as a mode flip,
      // not just as a redundant dispatch on an already-edited file.
      click(modeButton(view.container, 'Render'))
      await settle()
      expect(inSourceMode(view.container)).toBe(false)

      // Chip click #2 on the SAME lines. The host's navigation does not move
      // (`params.line === existing.tab.line`, so its adapter patches nothing),
      // which is why the nonce from line-target.ts is what makes the editor
      // treat this as a fresh navigation. Without it neither the jump nor the
      // flash happened — and the arm left behind could flash a later ordinary
      // open of the same line.
      ctx.betterSidebar.openFile(scope, '/tmp/readme.md', undefined, { line: 3, lineEnd: 5 })
      view.rerender(host(tab))
      await settle()

      expect(inSourceMode(view.container)).toBe(true)
      expect(landings).toHaveLength(2)
      expect(flashes).toHaveLength(2)
      // Both clicks flashed the SAME quoted span, starting where the caret
      // landed.
      expect(flashes[1]).toEqual(flashes[0])
      expect(flashes[0]?.from).toBe(landings[0])
      expect(flashes[1]?.from).toBe(landings[1])
    } finally {
      view.unmount()
    }
  })
})
