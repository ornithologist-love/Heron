import { useEffect, useState } from 'react'
import { IconChevronDownOutlineRegular, Menu } from '@deepseek-ai/dsh-client-ui-primitives'
import type { Context } from '../context-types.ts'
import type { SessionScope } from './api.ts'
import type { SidebarTab } from './state.ts'
import { t } from './locales.ts'
import {
  bottomTerminalContentId, terminalInstanceOf, terminalRunOf, webTerminals,
  type HostShellChoice,
} from './terminal-client.ts'
import css from './sidebar.module.css'

/**
 * Compact shell picker shown in the active terminal tab's right action slot.
 * Choosing a shell remembers it as the default and opens a new independent
 * terminal tab in the same pane using that shell.
 */
export function TerminalShellChip({ ctx, scope, tab, paneId }: {
  ctx: Context
  scope: SessionScope
  tab: SidebarTab
  paneId: string
}) {
  const [open, setOpen] = useState(false)
  const [shells, setShells] = useState<readonly HostShellChoice[]>([])
  const [selectedShell, setSelectedShell] = useState<string | undefined>(undefined)
  const [activeTitle, setActiveTitle] = useState<string | undefined>(undefined)

  const access = ctx.get?.('terminalAccess')
  const blocked = access?.blocked(scope.sessionId)
  const service = blocked ? undefined : webTerminals(ctx)
  const sessionId = scope.sessionId
  const contentId = bottomTerminalContentId(terminalRunOf(tab), terminalInstanceOf(tab))

  useEffect(() => {
    if (service?.launchShells === undefined) return
    const controller = new AbortController()
    void service.launchShells(sessionId, controller.signal)
      .then((catalog) => {
        if (controller.signal.aborted) return
        setShells(catalog.shells)
        setSelectedShell(catalog.selectedShell)
      })
      .catch(() => {})
    return () => { controller.abort() }
  }, [service, sessionId])

  useEffect(() => {
    if (service === undefined) return
    const view = service.view(sessionId, contentId, contentId)
    const sync = () => { setActiveTitle(view.state.getSnapshot().info?.title) }
    sync()
    return view.state.subscribe(sync)
  }, [service, sessionId, contentId])

  if (service === undefined || shells.length <= 1) return null

  const activeChoice = shells.find(shell => shell.name === activeTitle)
    ?? shells.find(shell => shell.path === selectedShell)
    ?? shells[0]
  if (activeChoice === undefined) return null

  const openWithShell = (shellPath: string) => {
    setOpen(false)
    const choice = shells.find(shell => shell.path === shellPath)
    if (choice === undefined) return
    service.selectShell?.(choice.path)
    setSelectedShell(choice.path)
    ctx.get('betterSidebar')?.openTab(
      { type: 'terminal-bottom', title: choice.name },
      scope,
      { paneId },
    )
  }

  return (
    <Menu
      open={open}
      onClose={() => { setOpen(false) }}
      portal
      compact
      align="end"
      anchor={(
        <button
          type="button"
          className={css.runtimeModeChip}
          data-dsh-terminal-shell-chip=""
          title={t('terminalNew')}
          aria-haspopup="menu"
          aria-expanded={open}
          onClick={() => { setOpen(value => !value) }}
        >
          {activeChoice.name}
          <IconChevronDownOutlineRegular size={12} />
        </button>
      )}
      items={shells.map(shell => ({
        id: shell.path,
        label: shell.name,
      }))}
      selectedId={activeChoice.path}
      onSelect={openWithShell}
    />
  )
}
