/**
 * Docking registers its built-in tabs and Code file viewer through the
 * same service that plugins use. The git tab combines the Git and session
 * changes views.
 *
 * `terminal-bottom` (#774) is the sixth: the plugin's OWN bottom-workbench
 * terminal, which is `bottomOnly` and therefore contributes no native tab
 * type. It is the one built-in whose carrier surface is asserted here.
 */
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ReactElement } from 'react'
import { VscCommentDiscussion, VscGitCommit, VscLayers } from 'react-icons/vsc'
// First import: browser globals before the xterm-carrying builtin graph loads.
import './browser-globals.ts'

import type { Context } from '../src/context-types.ts'
import { api } from '../src/client/api.ts'
import { createBetterSidebarService, isMultipleTab } from '../src/client/service.ts'
import { planFsReadOutcome } from '../src/client/editor-load.ts'
import { allStateLeaves, createSidebarStore } from '../src/client/state.ts'
import { builtinTabs } from '../src/client/builtins/tabs.tsx'
import { registerBuiltins } from '../src/client/builtins/index.ts'
import { terminalInstanceOf } from '../src/client/terminal-client.ts'

function setup(): { service: ReturnType<typeof createBetterSidebarService>; store: ReturnType<typeof createSidebarStore>; dispose: () => void } {
  const store = createSidebarStore()
  const service = createBetterSidebarService(store)
  const ctx = { get: (key: string) => key === 'betterSidebar' ? service : undefined } as unknown as Context
  const dispose = registerBuiltins(ctx, service)
  return { service, store, dispose }
}

describe('built-in tab registrations', () => {
  it('registers the 6 built-in tabs (the host owns the right-sidebar terminal and browser)', () => {
    const { service } = setup()
    expect(service.getTabs().map(t => t.id).sort()).toEqual(
      ['diff', 'editor', 'git', 'sidechat', 'subagent', 'terminal-bottom'],
    )
  })

  it('the terminal tab is bottom-only and never claims a native right-sidebar type', () => {
    // #774 / AGENTS §2: DSH's own right Sidebar already offers exactly one
    // `terminal` entry, and the mount lane pins that count. A plugin type that
    // also reached the native surface would add a second capsule for a page
    // the host's column cannot draw; `bottomOnly` is the whole mechanism.
    const { service } = setup()
    const terminal = service.getTab('terminal-bottom')
    expect(terminal).toBeDefined()
    expect(terminal?.bottomOnly).toBe(true)
    // Visible in the bottom + menu (hidden would remove it from the menu).
    expect(terminal?.hidden).not.toBe(true)
    expect(terminal?.icon).toBeDefined()
    expect(terminal?.component).toBeDefined()
    // Every other built-in keeps both surfaces.
    for (const descriptor of service.getTabs()) {
      if (descriptor.id === 'terminal-bottom') continue
      expect(descriptor.bottomOnly, descriptor.id).not.toBe(true)
    }
  })

  it('the git (changes) tab is a single-instance badge-carrying visible tab', () => {
    const { service } = setup()
    const changes = service.getTab('git')
    expect(typeof changes?.title === 'function' ? changes.title() : changes?.title).toBe('Git')
    expect(changes?.single).toBe(true)
    expect(changes?.hidden).not.toBe(true)
    expect(changes?.badge).toBeDefined()
    expect(changes?.component).toBeDefined()
  })

  it('every visible tab declares a non-empty, mutually distinct title', () => {
    // The title is the tab's identity in the native new-tab list (guide
    // page) and the tab strip: it must exist, and no two visible tabs may
    // share one (identical capsules would be indistinguishable).
    const { service } = setup()
    const visible = service.getTabs().filter(descriptor => descriptor.hidden !== true)
    expect(visible.length).toBeGreaterThan(0)
    for (const descriptor of visible) {
      const title = typeof descriptor.title === 'function' ? descriptor.title() : descriptor.title
      expect(title, `${descriptor.id} must declare a title`).toBeTruthy()
    }
    const titles = visible.map(descriptor =>
      typeof descriptor.title === 'function' ? descriptor.title() : descriptor.title)
    expect(new Set(titles).size, 'titles must differ per tab').toBe(visible.length)
  })

  it('every visible tab declares a non-empty, mutually distinct description', () => {
    // DSH 0.1.5-rc.1+ renders `description` under the title while the guide
    // lists at most 4 entries (a longer list drops every description). With
    // the host no longer substituting a generic fallback, a tab without one
    // renders the title alone — so every visible tab declares the real
    // purpose of its page, and no two may read identically.
    const { service } = setup()
    const visible = service.getTabs().filter(descriptor => descriptor.hidden !== true)
    expect(visible.length).toBeGreaterThan(0)
    for (const descriptor of visible) {
      expect(descriptor.description, `${descriptor.id} must declare a description`).toBeDefined()
      const line = typeof descriptor.description === 'function' ? descriptor.description() : descriptor.description
      expect(line, `${descriptor.id} description must be non-empty`).toBeTruthy()
    }
    const lines = visible.map(descriptor =>
      typeof descriptor.description === 'function' ? descriptor.description() : descriptor.description)
    expect(new Set(lines).size, 'descriptions must differ per tab').toBe(visible.length)
  })

  it('the changes tab declares only its pinned commit-model settings panel', () => {
    // The Git card's gear renders ONE custom panel: which provider/model
    // drafts commit messages (rendered, not a declarative toggle row,
    // because the option list is discovered at runtime through git.models).
    // No declarative toggle rows ride along with it.
    const { service } = setup()
    const settings = service.getTab('git')?.settings
    expect(typeof settings?.render).toBe('function')
    expect(settings?.toggles ?? []).toEqual([])
    expect(settings?.pluginToggles ?? []).toEqual([])
  })

  it('only diff is hidden from the + menu; editor is the visible files window (order 10)', () => {
    const { service } = setup()
    expect(service.getTabs().filter(t => t.hidden).map(t => t.id)).toEqual(['diff'])
    const editor = service.getTab('editor')
    expect(editor?.hidden).toBe(false)
    expect(editor?.order).toBe(10)
  })

  it('single-instance tabs use the single sugar', () => {
    const { service } = setup()
    for (const id of ['git', 'subagent']) {
      expect(service.getTab(id)?.single).toBe(true)
    }
  })

  it('the side chat tab sits between tasks and the removed terminal slot in the + menu', () => {
    const { service } = setup()
    const sidechat = service.getTab('sidechat')
    expect(sidechat?.order).toBe(35)
    expect(sidechat?.hidden).not.toBe(true)
  })

  it('side chat page mode is dynamic and defaults to one tab per thread', () => {
    const store = createSidebarStore()
    const service = createBetterSidebarService(store)
    const ctx = { get: (key: string) => key === 'betterSidebar' ? service : undefined } as unknown as Context
    const descriptor = builtinTabs(ctx).find(tab => tab.id === 'sidechat')
    if (descriptor === undefined) throw new Error('sidechat descriptor missing')
    expect(isMultipleTab(descriptor)).toBe(true)
    store.setPrefs({ ...store.getPrefs(), pluginSettings: { sidechat: { tabs: 'single' } } })
    expect(isMultipleTab(descriptor)).toBe(false)
  })

  it('deduplicates separate tabs by thread and reuses shared Side Chat when configured', () => {
    const { service, store } = setup()
    store.setSession('test-parent')
    const open = (threadId?: string) => service.openTab({
      type: 'sidechat',
      ...(threadId === undefined ? {} : { meta: { threadId } }),
    })
    const threads = () => allStateLeaves(store.getSnapshot().state!).flatMap(leaf =>
      leaf.tabs.filter(tab => tab.type === 'sidechat').map(tab => tab.meta))
    open('test-child-a')
    open('test-child-b')
    open('test-child-a')
    expect(threads()).toEqual([{ threadId: 'test-child-a' }, { threadId: 'test-child-b' }])
    store.setSession('test-parent-single')
    store.setPrefs({ ...store.getPrefs(), pluginSettings: { sidechat: { tabs: 'single' } } })
    open()
    open()
    expect(threads()).toEqual([{ autoCreate: true }])
  })

  it('mints Side Chat and terminal tab ids without crypto.randomUUID (#1166)', () => {
    // A GUI served over plain http:// on a LAN address is an INSECURE context:
    // `crypto` exists but `randomUUID` does not. The unguarded calls threw
    // here, so the host left a dead <div data-slot-error> instead of a tab.
    // getRandomValues is exempt from the secure-context restriction.
    const realCrypto = globalThis.crypto
    const insecure = {
      getRandomValues: (array: Uint32Array) => realCrypto.getRandomValues(array),
    }
    vi.stubGlobal('crypto', insecure)
    try {
      const tabs = builtinTabs({} as Context)
      const sidechat = tabs.find(tab => tab.id === 'sidechat')
      const terminal = tabs.find(tab => tab.id === 'terminal-bottom')
      const store = createSidebarStore()
      store.setSession('test-parent')
      const state = store.getSnapshot().state!
      const firstChat = sidechat?.createTab?.(state)
      const secondChat = sidechat?.createTab?.(state)
      expect(firstChat?.tab.id).toBeTruthy()
      expect(firstChat?.tab.id).not.toBe(secondChat?.tab.id)
      const firstShell = terminal?.createTab?.({} as never)
      const secondShell = terminal?.createTab?.({} as never)
      expect(firstShell?.tab.id).toBeTruthy()
      expect(firstShell?.tab.id).not.toBe(secondShell?.tab.id)
      const firstInstance = terminalInstanceOf(firstShell!.tab)
      expect(firstInstance).toBeTruthy()
      expect(firstInstance).not.toBe(terminalInstanceOf(secondShell!.tab))
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it('the subagent tab declares its auto-open, view, folding, and jobs settings', () => {
    const { service } = setup()
    const toggles = service.getTab('subagent')?.settings?.toggles ?? []
    expect(toggles.map(t => t.key)).toEqual(['autoOpenSubagent', 'autoOpenJobs', 'tasksViewMode',
      'tasksAutoFoldSettled', 'tasksAutoFoldBranches', 'tasksAutoFoldIdle', 'jobsAutoCollapse'])
    // The default-view row is a graph/tree select (values are strings).
    const viewMode = toggles[2]
    expect(viewMode?.type).toBe('select')
    expect((viewMode?.options ?? []).map(o => o.value)).toEqual(['graph', 'tree'])
    for (const toggle of toggles.slice(3)) {
      expect(toggle.type ?? 'switch', toggle.key).toBe('switch')
      expect(typeof toggle.title === 'function' ? toggle.title() : toggle.title, toggle.key).toBeTruthy()
      expect(typeof toggle.desc === 'function' ? toggle.desc() : toggle.desc, toggle.key).toBeTruthy()
    }
  })

  it('the editor tab declares its merged-mode (embedded file tree) and exclude-pattern settings', () => {
    const { service } = setup()
    const toggles = service.getTab('editor')?.settings?.toggles ?? []
    // The workspace-fence switch is gone with the fence itself.
    expect(toggles.map(t => t.key)).toEqual(['editorExplorer', 'explorerExclude'])
    expect(toggles[0]?.title).toBeDefined()
    expect(toggles[0]?.desc).toBeDefined()
    // The merged mode is an iconed select (merged vs separate), not a switch.
    expect(toggles[0]?.type).toBe('select')
    const options = toggles[0]?.options ?? []
    expect(options.map(o => o.value)).toEqual([true, false])
    expect(options.every(o => o.icon !== undefined && o.title !== undefined)).toBe(true)
    // The exclude list is a patterns row (editable string list): title/desc
    // plus the add-input placeholder the shared row renderer reads.
    expect(toggles[1]?.type).toBe('patterns')
    expect(toggles[1]?.title).toBeDefined()
    expect(toggles[1]?.desc).toBeDefined()
    expect(toggles[1]?.patternsPlaceholder).toBeDefined()
    // The open-with configuration (SSH host + custom editors) is the custom
    // panel rendered below the declarative rows.
    expect(service.getTab('editor')?.settings?.render).toBeDefined()
    // The plugin-owned row (its value lives in pluginSettings['editor'], which
    // EditorHost reads as `openWithPluginTargets`): a plain switch, default
    // off = the host-first behavior.
    const pluginToggles = service.getTab('editor')?.settings?.pluginToggles ?? []
    expect(pluginToggles.map(t => t.key)).toEqual(['openWithPluginTargets'])
    expect(pluginToggles[0]?.title).toBeDefined()
    expect(pluginToggles[0]?.desc).toBeDefined()
    expect(pluginToggles[0]?.type).toBeUndefined()
  })

  it('every built-in tab carries the settings-surface icon', () => {
    const { service } = setup()
    for (const tab of service.getTabs()) {
      expect(tab.icon, tab.id).toBeDefined()
    }
  })

  it('the tab glyphs say what the page shows (colored, token-driven)', () => {
    const { service } = setup()
    const iconOf = (id: string): ReactElement => {
      const icon = service.getTab(id)?.icon
      expect(icon, id).toBeDefined()
      return (typeof icon === 'function' ? icon(14) : icon) as ReactElement
    }
    // Every colored glyph is [wrapper][glyph]; unwrap the themed wrapper.
    const glyphOf = (id: string): unknown => {
      const wrapper = iconOf(id) as ReactElement<{ children?: ReactElement }>
      return (wrapper.props.children as ReactElement | undefined)?.type ?? wrapper.type
    }
    // Tasks lists subagent sessions AND background jobs — layered sheets say
    // "work running in the background"; a checklist glyph would say "to-do
    // list", which this page is not.
    expect(glyphOf('subagent')).toBe(VscLayers)
    expect(glyphOf('git')).toBe(VscGitCommit)
    expect(glyphOf('sidechat')).toBe(VscCommentDiscussion)
  })
})

describe('side chat close releases the legacy agent handle', () => {
  const scope = { sessionId: 'parent' }

  function bound(threadId: string) {
    return { id: `sidechat:${threadId}`, type: 'sidechat', title: 'Side Chat', meta: { threadId } }
  }

  const close = builtinTabs({} as Context).find(tab => tab.id === 'sidechat')?.onClose
  afterEach(() => { vi.restoreAllMocks() })

  it('only asks the legacy agent owner to dispose when the closed tab has a thread', async () => {
    const dispose = vi.spyOn(api, 'sidechatDispose').mockRejectedValue(new Error('agent already gone'))
    close?.(bound('test-child'), scope)
    close?.({ id: 'sidechat:new', type: 'sidechat', title: 'Untitled', meta: { autoCreate: true } }, scope)
    expect(dispose.mock.calls).toEqual([['test-child']])
  })
})

describe('built-in file viewer registrations', () => {
  it('registers Code as the only built-in viewer', () => {
    const { service } = setup()
    expect(service.getFileViewers().map(viewer => viewer.id)).toEqual(['code'])
  })

  it('the yielded viewer ids stay registrable by external plugins (public contract)', () => {
    const { service } = setup()
    // Dropping the built-in descriptors must not freeze the ids: the
    // registry API keeps accepting them from third-party plugins.
    const dispose = service.registerFileViewer({
      id: 'image',
      exts: ['png'],
      fetchStrategy: 'mediaUrl',
      component: () => null,
    })
    expect(service.matchFileViewer('photo.png')?.id).toBe('image')
    dispose()
    expect(service.matchFileViewer('photo.png')?.id).toBe('code')
  })

  it('code is the catch-all at the lowest priority', () => {
    const { service } = setup()
    const code = service.getFileViewers().find(v => v.id === 'code')
    expect(code?.exts).toEqual([])
    expect(code?.priority).toBe(-100)
    expect(code?.fetchStrategy).toBe('fsRead')
    expect(code?.settings?.toggles?.map(toggle => toggle.key)).toEqual(['editorGitGutter'])
    for (const path of ['example.html', 'example.htm', 'example.jsonl', 'example.ndjson', 'example.xml', 'example.yaml', 'example.zzz']) {
      expect(service.matchFileViewer(path)?.id, path).toBe('code')
    }
  })

  it('the Markdown plugin claims its file extensions while mounted', async () => {
    const { service } = setup()
    const { markdownViewer } = await import('../../markdown-editor/src/client/index.tsx')
    expect(service.matchFileViewer('readme.md')?.id).toBe('code')
    const dispose = service.registerFileViewer(markdownViewer)
    expect(service.matchFileViewer('readme.md')?.id).toBe('markdown')
    expect(service.matchFileViewer('readme.markdown')?.id).toBe('markdown')
    expect(service.matchFileViewer('readme.md', new Uint8Array([0x61]))?.id).toBe('markdown')
    dispose()
    expect(service.matchFileViewer('readme.md')?.id).toBe('code')
  })

  it('an unknown-extension binary reaches the unsupported file fallback', () => {
    const { service } = setup()
    expect(service.matchFileViewer('blob.zzz')?.id).toBe('code')
    expect(service.getFileViewers().some(v => v.detect !== undefined)).toBe(false)
    expect(service.matchFileViewer('blob.zzz', new Uint8Array([0x01, 0x00, 0x02]))?.id).toBe('code')
    const code = service.getFileViewers().find(v => v.id === 'code')
    expect(planFsReadOutcome(code!, {
      kind: 'binary',
      size: 3,
      head: Buffer.from([0x01, 0x00, 0x02]).toString('base64'),
    }, (head) => service.matchFileViewer('blob.zzz', head), () => '/media')).toEqual({ kind: 'binary' })
  })

  it('every built-in viewer carries the declarative settings surface (title + icon)', () => {
    const { service } = setup()
    for (const viewer of service.getFileViewers()) {
      expect(viewer.title, viewer.id).toBeDefined()
      expect(viewer.icon, viewer.id).toBeDefined()
    }
  })
})

describe('built-in disposer', () => {
  it('unregisters everything (HMR-safe)', () => {
    const { service, dispose } = setup()
    dispose()
    expect(service.getTabs()).toHaveLength(0)
    expect(service.getFileViewers()).toHaveLength(0)
    // The disposer is idempotent.
    dispose()
  })
})
