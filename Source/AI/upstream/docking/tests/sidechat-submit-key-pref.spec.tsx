// Anchor: docs/host-contracts.md
import './browser-globals.ts'
import { describe, expect, it } from 'vitest'
import { loadPrefs, sidechatTabsModeOf, type SidebarSettingsClient } from '../src/client/prefs.ts'
import {
  SIDEBAR_PREFS_DEFAULTS,
  SIDECHAT_PREFS_ID,
  SIDECHAT_TABS_SETTING,
} from '../src/prefs-shared.ts'
import { builtinTabs } from '../src/client/builtins/tabs.tsx'
import type { Context } from '../src/context-types.ts'

/** A fake settings wire face whose settingsGet resolves to one raw value. */
const wire = (value: unknown): SidebarSettingsClient => ({
  settingsGet: async () => ({ value, revision: 1 }),
  settingsUpdate: async () => ({ value, revision: 2 }),
})

/** The side-chat descriptor as the service would register it. */
function sidechatDescriptor() {
  const descriptor = builtinTabs({} as Context).find(tab => tab.id === SIDECHAT_PREFS_ID)
  if (descriptor === undefined) throw new Error('the side-chat tab descriptor is missing')
  return descriptor
}

describe('side-chat page preference', () => {
  it('validates the page mode and defaults to one tab per thread', async () => {
    expect(sidechatTabsModeOf(SIDEBAR_PREFS_DEFAULTS)).toBe('multiple')
    expect(sidechatTabsModeOf(await loadPrefs(wire({
      pluginSettings: { sidechat: { tabs: 'single' } },
    })))).toBe('single')
    expect(sidechatTabsModeOf(await loadPrefs(wire({
      pluginSettings: { sidechat: { tabs: 'not-a-mode' } },
    })))).toBe('multiple')
  })

  it('only exposes the tab mode now that the host owns the submit preference', () => {
    const rows = sidechatDescriptor().settings?.pluginToggles ?? []
    expect(rows.map(row => row.key)).toEqual([SIDECHAT_TABS_SETTING])
    expect(rows[0]?.options?.map(option => option.value)).toEqual(['single', 'multiple'])
  })
})
