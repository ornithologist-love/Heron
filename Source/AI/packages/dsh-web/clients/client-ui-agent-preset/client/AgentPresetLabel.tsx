/** Change the session's tool set between turns. */
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import { useEffect, useState } from 'react'
import type { SnapshotStore } from '@deepseek-ai/dsh-client-store'
import type { InjectFace, PropsLocale, PropsRuntime } from '@deepseek-ai/dsh-client-ui-slots'
import { IconAgentPresetOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
// Type-only: pulls the ui-conversation SlotMap merge (the header actions).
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
  PropsRuntime<'conversation.session.header.actions'>
  & PropsLocale<'settings.agentPreset'>
  & InjectFace<AgentPresetLabelInjected>

/**
 * Render this session's agent-preset name beside its title.
 * @param props - composed slot props.
 * @returns the label, or null when the session records no preset or its
 * preset belongs to another presenter.
 */
export function AgentPresetLabel({
  sessionId, configure, useSessions, useAgentPresets, hiddenPrefixes, load, t,
}: AgentPresetLabelProps) {
  const [pending, setPending] = useState(false)
  const [error, setError] = useState('')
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

  const option = runtimeModes.find(entry => entry.id === shown) ?? options.find(entry => entry.id === shown)
  const text = option === undefined ? undefined : presetDisplayText(option, t)
  if (runtimeModes.some(entry => entry.id === shown)) return (
    <span className={css.label} title={text?.description}>
      <IconAgentPresetOutlineRegular size={14} className={css.icon} />
      <select aria-label="运行模式" value={shown} disabled={busy || pending}
        onChange={async event => {
          const mode = event.currentTarget.value
          setPending(true)
          setError('')
          try { await configure(sessionId, mode) }
          catch (cause) { setError(cause instanceof Error ? cause.message : String(cause)) }
          finally { setPending(false) }
        }}>
        {runtimeModes.map(mode => <option key={mode.id} value={mode.id}>{mode.name}</option>)}
      </select>
      {error && <span role="alert" title={error}>{error}</span>}
    </span>
  )
  return (
    <span className={css.label} title={text?.description ?? t('headerHint')}>
      <IconAgentPresetOutlineRegular size={14} className={css.icon} />
      {text?.name ?? shown}
    </span>
  )
}
