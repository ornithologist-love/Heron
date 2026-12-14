// @vitest-environment jsdom
import { createElement, type ComponentType, type ReactNode } from 'react'
import { act } from 'react-dom/test-utils'
import { expect, it, vi } from 'vitest'
import type { Context, SidebarSlotRegisterOptions } from '../src/context-types.ts'
import { registerFileOpenNotice } from '../src/client/file-open-notice.ts'
import { renderRoot, setupReactAct } from './test-utils.ts'

setupReactAct()

it('replaces a burst of missing-file notices in one transient shell toast', () => {
  vi.useFakeTimers()
  let overlay: ReactNode = null
  let dispose: (() => void) | undefined
  const unregister = vi.fn()
  const ctx = {
    effect: (register: () => () => void) => { dispose = register() },
    slots: {
      inject: (_slot: string, register: () => () => void) => register(),
      register: (options: SidebarSlotRegisterOptions, component: ComponentType) => {
        expect(options.name).toBe('shell.overlay')
        overlay = createElement(component, options.inject?.())
        return unregister
      },
    },
  } as unknown as Context
  const report = registerFileOpenNotice(ctx)
  const { unmount } = renderRoot(overlay)
  const alerts = () => [...document.querySelectorAll('[role="alert"]')].map(alert => alert.textContent)
  try {
    for (let index = 1; index <= 100; index += 1) {
      act(() => { report(`Missing fixture ${index}`) })
      expect(alerts()).toEqual([`Missing fixture ${index}`])
    }
    act(() => { vi.runAllTimers() })
    expect(alerts()).toEqual([])

    act(() => { report('Missing fixture') })
    expect(alerts()).toEqual(['Missing fixture'])
    act(() => { dispose?.() })
    expect(unregister).toHaveBeenCalledOnce()
    expect(alerts()).toEqual([])
  } finally {
    unmount()
    vi.useRealTimers()
  }
})
