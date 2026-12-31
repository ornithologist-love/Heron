/** Change the session's tool set between turns. */
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import { useEffect, useState } from 'react'
import type { SnapshotStore } from '@deepseek-ai/dsh-client-store'
import type { InjectFace, PropsLocale, PropsRuntime } from '@deepseek-ai/dsh-client-ui-slots'
import { Button, IconAgentPresetOutlineRegular, IconChevronDownOutlineRegular, IconWarningOutlineRegular, Menu, Toast } from '@deepseek-ai/dsh-client-ui-primitives'
// Type-only: pulls the ui-conversation SlotMap merge (the header utilities).
import type {} from '@deepseek-ai/dsh-client-ui-conversation/client'
import type {} from '@deepseek-ai/dsh-agent-preset-registry/types'
import type { AgentPresetSettingsState } from './settings-store.ts'
import { runtimeModes } from './settings-store.ts'
import { presetDisplayText } from './locales.ts'
import { hidesPreset } from './preset-visibility.ts'
import css from './AgentPresetLabel.module.css'

/** Registration-side business face for the header label. */
export interface AgentPresetLabelInjected {
  configure: (sessionId: SessionId, mode: string) => Promise<void>
  hooks: {
    /** Roster snapshot bound by the renderer as useAgentPresets. */
    agentPresets: SnapshotStore<AgentPresetSettingsState>
  }
  /** Preset ids this deployment presents elsewhere; the label hides for them. */
  hiddenPrefixes: readonly string[]
  /** Read the roster, so the label can show a name rather than an id. */
  load: () => Promise<void>
}

/** Full component props. */
export type AgentPresetLabelProps =
  PropsRuntime<'conversation.session.header.utilities'>
  & PropsLocale<'settings.agentPreset'>
  & InjectFace<AgentPresetLabelInjected>

/**
 * Render the session's mode picker or read-only preset in the header utilities.
 * @param props - composed slot props.
 * @returns the label, or null when the session records no preset or its
 * preset belongs to another presenter.
 */
export function AgentPresetLabel({
  sessionId, configure, useSessions, useAgentPresets, hiddenPrefixes, load, t,
}: AgentPresetLabelProps) {
  const busy = useSessions(state => state.byId[sessionId]?.running === true)
  const preset = useSessions((state) => {
    const value = state.byId[sessionId]?.projectionValues?.agentPreset
    return typeof value === 'string' ? value : undefined
  })
  const options = useAgentPresets(state => state.options)
  const shown = preset !== undefined && !hidesPreset(preset, hiddenPrefixes)
    ? preset : undefined

  useEffect(() => {
    // Deployments that compose no presets never label anything, so the roster
    // is only worth a request once a session reports one this package presents.
    if (shown !== undefined && !runtimeModes.some(mode => mode.id === shown)) void load()
  }, [shown, load])

  if (shown === undefined) return null

  const mode = runtimeModes.find(entry => entry.id === shown)
  if (mode) return <ModeMenu key={sessionId} mode={mode} busy={busy} configure={id => configure(sessionId, id)} />
  const option = options.find(entry => entry.id === shown)
  const text = option === undefined ? undefined : presetDisplayText(option, t)
  return (
    <span className={css.label} title={text?.description ?? t('headerHint')}>
      <IconAgentPresetOutlineRegular size={14} className={css.icon} />
      {text?.name ?? shown}
    </span>
  )
}

function ModeMenu({ mode, busy, configure }: {
  mode: typeof runtimeModes[number]
  busy: boolean
  configure: (id: string) => Promise<void>
}) {
  const [open, setOpen] = useState(false)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState('')
  useEffect(() => { if (busy) setOpen(false) }, [busy])

  async function select(id: string) {
    setOpen(false)
    if (id === mode.id || busy || pending) return
    setPending(true)
    setError('')
    try { await configure(id) }
    catch (cause) { setError(cause instanceof Error ? cause.message : String(cause)) }
    finally { setPending(false) }
  }

  return <>
    <Menu open={open} onClose={() => setOpen(false)} portal align="end" autoFocus
      items={runtimeModes.map(entry => ({ id: entry.id, label: entry.name }))}
      selectedId={mode.id} onSelect={id => void select(id)}
      anchor={(
        <Button size="sm" className={css.mode} title={mode.description}
          disabled={busy || pending} aria-busy={pending} aria-haspopup="menu" aria-expanded={open}
          onClick={() => setOpen(value => !value)}>
          <IconAgentPresetOutlineRegular size={14} />
          {mode.name}
          <IconChevronDownOutlineRegular size={12} />
        </Button>
      )}
    />
    {error && <Toast text={error} icon={<IconWarningOutlineRegular />} holdMs={8000} onDone={() => setError('')} />}
  </>
}
