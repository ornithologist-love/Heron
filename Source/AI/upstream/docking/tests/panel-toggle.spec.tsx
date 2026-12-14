/**
 * 会话头里的面板开关（`Sidebar.tsx` 的 `PanelToggle`，每个 PANEL_SIDES 一个）。
 *
 * 钉住三条行为：
 * - **宿主右侧面板展开时入口照常渲染**。早先这里在 `useRightPanelOpen()` 为真时早退，
 *   结果「先开右栏就再也打不开工作台」——宿主右栏那簇控件在右栏列内，本入口在会话头
 *   utilities（中间列），两列不重叠，没有隐藏的理由。
 * - 每个 side 的开关只翻转**自己那一侧**的 `panels[side].open`。
 * - 文案随开合在 `PANEL_SIDE_META` 的 expand / collapse 两个 key 之间切换。
 */
// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest'
import { createElement } from 'react'
import { act } from 'react-dom/test-utils'
// First import: browser globals before the primitive-carrying sidebar graph loads.
import './browser-globals.ts'
import { renderRoot, setupReactAct } from './test-utils.ts'
import { PanelToggle } from '../src/client/Sidebar.tsx'
import { PANEL_SIDES, PANEL_SIDE_META, createSidebarStore, type PanelSide } from '../src/client/state.ts'
import { t } from '../src/client/locales.ts'

setupReactAct()

function renderToggle(side: PanelSide): { unmount: () => void; store: ReturnType<typeof createSidebarStore> } {
  const store = createSidebarStore()
  store.setSession('s1')
  const view = renderRoot(createElement(PanelToggle, { store, side }))
  return { unmount: view.unmount, store }
}

/** 宿主右侧面板**展开**态的控件：可见的 `[data-sidebar-right-toggle]`。 */
function appendExpandedRightPanelControl(): void {
  const element = document.createElement('button')
  element.setAttribute('data-sidebar-right-toggle', 'true')
  element.getBoundingClientRect = () => ({
    x: 900, y: 10, left: 900, top: 10, width: 28, height: 28, right: 928, bottom: 38,
    toJSON: () => ({}),
  }) as DOMRect
  document.body.append(element)
}

afterEach(() => {
  for (const element of document.querySelectorAll('[data-sidebar-right-toggle]')) element.remove()
})

describe('会话头面板开关', () => {
  it('宿主右侧面板展开时仍然渲染入口', () => {
    appendExpandedRightPanelControl()
    const { unmount } = renderToggle('left')
    try {
      expect(document.querySelector('[data-dsh-left-toggle]'), '右栏展开也要有左侧抽屉入口').not.toBeNull()
    } finally {
      unmount()
    }
  })

  it.each(PANEL_SIDES)('%s 开关只翻转自己那一侧，文案随开合切换', (side) => {
    const { unmount, store } = renderToggle(side)
    try {
      const element = document.querySelector<HTMLButtonElement>(`[data-dsh-panel-toggle="${side}"]`)
      if (element === null) throw new Error(`missing element: ${side} toggle`)
      expect(element.getAttribute('aria-label')).toBe(t(PANEL_SIDE_META[side].expandLabel))
      act(() => { element.dispatchEvent(new MouseEvent('click', { bubbles: true })) })
      const panels = store.getSnapshot().state!.panels
      for (const other of PANEL_SIDES) expect(panels[other].open).toBe(other === side)
      expect(element.getAttribute('aria-label')).toBe(t(PANEL_SIDE_META[side].collapseLabel))
      expect(element.getAttribute('aria-pressed')).toBe('true')
    } finally {
      unmount()
    }
  })
})
