/** Every plugin gets a stable resource owner and the live conversation carrier. */
// @vitest-environment jsdom
import { it, expect } from 'vitest'
import { createElement, useEffect } from 'react'
import { TabContent } from '../src/client/sidebar/TabContent.tsx'
import { createSidebarStore } from '../src/client/state.ts'
import { createBetterSidebarService, type TabComponentProps } from '../src/client/service.ts'
import { renderRoot, setupReactAct } from './test-utils.ts'
setupReactAct()
it('retains an external page and workspace identity while updating conversation actions', () => {
  const store = createSidebarStore(), service = createBetterSidebarService(store)
  let mounts = 0, loads = 0, latest!: TabComponentProps
  function Page(props: TabComponentProps) {
    latest = props
    useEffect(() => { mounts++ }, [])
    useEffect(() => { loads++ }, [props.workspace])
    return createElement('div', null, props.scope.sessionId)
  }
  service.registerTab({ id: 'mock:external', title: 'Mock', single: true, lifetime: 'workspace', component: Page })
  const ctx = { get: (key: string) => key === 'betterSidebar' ? service : undefined }
  const common = { ctx: ctx as never, store, tab: { id: 'mock-page', type: 'mock:external', title: 'Mock' },
    paneId: 'mock-pane', cwd: '/mock-root', workspaceKey: '/mock-root', visible: true,
    expanded: [], revealed: [], localeRevision: 'mock', tabsVersion: 0,
    onToggleDir() {}, onReferenceFile() {}, onOpenDiff() {}, onSubagentJump() {} }
  const view = renderRoot(createElement(TabContent, { ...common, sessionId: 'mock-A' }))
  try {
    const owner = latest.workspace
    view.rerender(createElement(TabContent, { ...common, sessionId: 'mock-B' }))
    expect(latest.workspace).toBe(owner)
    expect(latest.scope.sessionId).toBe('mock-B')
    expect(mounts).toBe(1)
    expect(loads).toBe(1)
    view.rerender(createElement(TabContent, { ...common, workspaceKey: '/mock-other', cwd: '/mock-other', sessionId: 'mock-C' }))
    expect(latest.workspace?.key).toBe('/mock-other')
    expect(loads).toBe(2)
  } finally { view.unmount() }
})
