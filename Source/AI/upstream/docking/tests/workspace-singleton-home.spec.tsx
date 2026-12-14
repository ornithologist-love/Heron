// @vitest-environment jsdom
import { expect, it } from 'vitest'
import { builtinTabs } from '../src/client/builtins/tabs.tsx'
import { createBetterSidebarService } from '../src/client/service.ts'
import { allStateLeaves, createSidebarStore, ensureCenter } from '../src/client/state.ts'

it('reuses tool homes across panes and workspace sessions, without collapsing file documents', async () => {
  const store = createSidebarStore({ loadSync: () => null, load: async () => null, save: async () => {} })
  await store.hydrateLayout()
  const service = createBetterSidebarService(store)
  for (const tab of builtinTabs({} as never)) {
    if (tab.id === 'editor' || tab.id === 'git') service.registerTab(tab)
  }
  // PGR Studio is an external plugin; this is the public descriptor it uses.
  service.registerTab({ id: 'pgr-studio', title: 'PGR Studio', single: true, component: () => null })
  const tabs = () => allStateLeaves(store.getSnapshot().state!).flatMap(pane => pane.tabs)
  const homes = () => tabs().filter(tab => ['editor', 'git', 'pgr-studio'].includes(tab.type) && !tab.path)
  store.setSession('mock-a', '/w', '/w')
  store.reduce(ensureCenter)
  for (const type of ['pgr-studio', 'editor', 'git']) service.openTab({ type, target: 'right' })
  const first = homes().map(tab => tab.id).sort()
  expect(first).toHaveLength(3)
  store.setSession('mock-b', '/w', '/w')
  for (const type of ['pgr-studio', 'editor', 'git']) {
    service.openTab({ type, id: 'second-' + type, target: 'center' })
  }
  expect(homes().map(tab => tab.id).sort()).toEqual(first)
  for (const path of ['/w/one.md', '/w/two.md', '/w/one.md']) service.openTab({ type: 'editor', path })
  expect(tabs().filter(tab => tab.type === 'editor' && tab.path).map(tab => tab.path).sort())
    .toEqual(['/w/one.md', '/w/two.md'])
  expect(homes().map(tab => tab.id).sort()).toEqual(first)
})
