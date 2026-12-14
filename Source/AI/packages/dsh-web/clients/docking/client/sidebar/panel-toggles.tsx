/**
 * The panel expand/collapse controls — one per {@link PANEL_SIDES} entry —
 * plus a compact Layout Presets menu (switch / save / set default / delete /
 * reset).
 *
 * Mounted in `conversation.session.header.corner` (`kind: 'single'`,
 * `priority: -10`), which shadows DSH's native `ui-sidebar-right` expand
 * button (`priority: 0`). Because DSH renders `header.corner` for BOTH blank
 * new sessions and active conversations (whereas `header.utilities` is hidden
 * on blank sessions and `composer.dock` is only rendered for `variant === 'composer'`),
 * one registration covers every session state without polling `session.phase`.
 */
import { useCallback, useState, useSyncExternalStore } from 'react'
import { Menu, Tooltip, type MenuEntry } from '@deepseek-ai/dsh-client-ui-primitives'
import type { Context } from '../../context-types.ts'
import { PANEL_SIDES, listPresets, type SidebarStore, type WorkbenchPreset } from '../state.ts'
import { PanelToggle } from '../Sidebar.tsx'
import { t } from '../locales.ts'
import css from '../sidebar.module.css'

/** Shadows `ui-sidebar-right`'s default priority (0) in `header.corner`. */
const CORNER_PRIORITY = -10

function LayoutGridGlyph() {
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" aria-hidden="true">
      <rect x="1.75" y="1.75" width="4.25" height="4.25" rx="1" fill="none" stroke="currentColor" strokeWidth="1.25" />
      <rect x="8" y="1.75" width="4.25" height="4.25" rx="1" fill="none" stroke="currentColor" strokeWidth="1.25" />
      <rect x="1.75" y="8" width="4.25" height="4.25" rx="1" fill="none" stroke="currentColor" strokeWidth="1.25" />
      <rect x="8" y="8" width="4.25" height="4.25" rx="1" fill="none" stroke="currentColor" strokeWidth="1.25" />
    </svg>
  )
}

function presetLabel(preset: WorkbenchPreset): string {
  return preset.labelKey !== undefined ? t(preset.labelKey) : preset.name
}

export function LayoutPresetMenu(props: { store: SidebarStore }) {
  const { store } = props
  const [open, setOpen] = useState(false)
  const [savingName, setSavingName] = useState<string | null>(null)
  const subscribe = useCallback((callback: () => void) => store.subscribe(callback), [store])

  const layoutDoc = useSyncExternalStore(
    subscribe,
    useCallback(() => store.getLayoutDoc(), [store]),
  )
  const externalPresets = useSyncExternalStore(
    subscribe,
    useCallback(() => store.getRegisteredWorkspacePresets(), [store]),
  )
  const activePresetId = useSyncExternalStore(
    subscribe,
    useCallback(() => store.getActivePresetId(), [store]),
  )
  const presets = listPresets(layoutDoc, externalPresets)
  const activePreset = presets.find(p => p.id === activePresetId)
  const isExternal = activePreset !== undefined && externalPresets.includes(activePreset)
  const canDeleteActive = activePreset !== undefined && !isExternal && activePreset.builtin !== true
  const canSetDefault = activePreset !== undefined && !isExternal && layoutDoc.defaultPresetId !== activePresetId

  const items: MenuEntry[] = [
    { type: 'label', id: 'heading-presets', text: t('layoutPresets') },
    ...presets.map(preset => ({
      id: `preset:${preset.id}`,
      label: preset.id === layoutDoc.defaultPresetId
        ? `${presetLabel(preset)} (${t('layoutPresetDefaultTag')})`
        : presetLabel(preset),
    })),
    { type: 'separator', id: 'sep-actions' },
    { id: 'action:save', label: t('saveLayoutPreset') },
    { id: 'action:setDefault', label: t('setDefaultLayoutPreset'), disabled: !canSetDefault },
    ...(canDeleteActive ? [{ id: 'action:delete', label: t('deleteLayoutPreset'), danger: true }] : []),
    { id: 'action:reset', label: t('resetWorkspaceLayout') },
  ]

  const commitSavePreset = (): void => {
    const trimmed = (savingName ?? '').trim()
    setSavingName(null)
    if (trimmed !== '') {
      store.saveCurrentAsPreset(trimmed)
    }
  }

  return (
    <div className={css.layoutMenuAnchor}>
      <Menu
        open={open}
        onClose={() => { setOpen(false) }}
        items={items}
        selectedId={activePresetId === undefined ? undefined : `preset:${activePresetId}`}
        onSelect={(id) => {
          setOpen(false)
          if (id.startsWith('preset:')) {
            store.applyPreset(id.slice('preset:'.length))
          } else if (id === 'action:save') {
            setSavingName('')
          } else if (id === 'action:setDefault' && activePresetId !== undefined) {
            store.setDefaultPreset(activePresetId)
          } else if (id === 'action:delete' && activePresetId !== undefined) {
            store.deletePreset(activePresetId)
          } else if (id === 'action:reset') {
            store.resetWorkspaceLayout()
          }
        }}
        portal
        compact
        align="end"
        anchor={(
          <Tooltip label={t('layoutPresets')} side="bottom" delayMs={500}>
            <button
              type="button"
              className={css.toggleButton}
              data-dsh-layout-menu-trigger=""
              aria-label={t('layoutPresets')}
              aria-expanded={open}
              onClick={() => { setOpen(v => !v); setSavingName(null) }}
            >
              <LayoutGridGlyph />
            </button>
          </Tooltip>
        )}
      />
      {savingName !== null && (
        <div className={css.layoutSavePopover} data-dsh-layout-save-popover="">
          <input
            type="text"
            className={css.layoutSaveInput}
            value={savingName}
            placeholder={t('layoutPresetNamePlaceholder')}
            autoFocus
            onChange={(event) => { setSavingName(event.target.value) }}
            onKeyDown={(event) => {
              if (event.key === 'Enter') {
                event.preventDefault()
                commitSavePreset()
              } else if (event.key === 'Escape') {
                event.preventDefault()
                setSavingName(null)
              }
            }}
          />
          <button
            type="button"
            className={css.layoutSaveBtn}
            disabled={savingName.trim() === ''}
            onClick={commitSavePreset}
          >
            {t('save')}
          </button>
          <button
            type="button"
            className={css.layoutSaveBtnSecondary}
            onClick={() => { setSavingName(null) }}
          >
            {t('cancel')}
          </button>
        </div>
      )}
    </div>
  )
}

export function PanelToggleBar({ store }: { store: SidebarStore }) {
  return (
    <div className={css.panelToggleBar} data-dsh-panel-toggles>
      {PANEL_SIDES.map(side => <PanelToggle key={side} store={store} side={side} />)}
      <LayoutPresetMenu store={store} />
    </div>
  )
}

interface WorkbenchMountLike {
  subscribe(listener: () => void): () => void
  getSnapshot(): unknown
}

function CornerPanelToggleBar({ store, workbenchMount }: { store: SidebarStore; workbenchMount?: WorkbenchMountLike }) {
  const subscribe = useCallback(
    (cb: () => void) => (workbenchMount === undefined ? () => {} : workbenchMount.subscribe(cb)),
    [workbenchMount],
  )
  const getSnapshot = useCallback(
    () => (workbenchMount === undefined ? undefined : workbenchMount.getSnapshot()),
    [workbenchMount],
  )
  const workbenchMounted = useSyncExternalStore(subscribe, getSnapshot) !== undefined
  if (workbenchMounted) return null
  return <PanelToggleBar store={store} />
}

/** Register the panel toggles + layout presets menu in the conversation header corner (hidden when desktop SessionWorkbench header owns them). */
export function registerPanelToggles(ctx: Context, store: SidebarStore, workbenchMount?: WorkbenchMountLike): () => void {
  return ctx.slots.inject('conversation.session.header.corner', () => ctx.slots.register({
    name: 'conversation.session.header.corner',
    id: 'dsh-better-sidebar:panel-toggles',
    priority: CORNER_PRIORITY,
    registrant: 'dsh-better-sidebar',
  }, () => <CornerPanelToggleBar store={store} workbenchMount={workbenchMount} />))
}
