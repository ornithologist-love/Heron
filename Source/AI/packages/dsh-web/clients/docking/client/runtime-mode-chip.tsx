/**
 * The workbench replaces the conversation header. Use its session configuration RPC.
 */
import { useState } from 'react'
import { IconChevronDownOutlineRegular, Menu } from '@deepseek-ai/dsh-client-ui-primitives'
import { runtimeModeOf, type RuntimeMode } from './runtime-mode.ts'
import { t, type CopyKey } from './locales.ts'
import css from './sidebar.module.css'

const LABEL_KEYS: Record<RuntimeMode, CopyKey> = {
  solo: 'runtimeModeSolo',
  orchestrated: 'runtimeModeOrchestrated',
}

export function RuntimeModeChip({ mode, runningMode, configure }: {
  mode: RuntimeMode | undefined
  runningMode?: RuntimeMode
  configure: (value: RuntimeMode) => Promise<void>
}) {
  const [open, setOpen] = useState(false)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState('')
  if (mode === undefined) return null
  const select = async (id: string) => {
    setOpen(false)
    const next = runtimeModeOf(id)
    if (!next || next === mode || pending) return
    setError('')
    setPending(true)
    try { await configure(next) }
    catch (cause) { setError(cause instanceof Error ? cause.message : String(cause)) }
    finally { setPending(false) }
  }
  return (
    <Menu open={open} onClose={() => setOpen(false)} portal align="end" autoFocus
      anchor={<button type="button" className={css.runtimeModeChip} data-runtime-mode={mode}
        title={error || t('runtimeModeHint')}
        disabled={pending} aria-busy={pending} aria-haspopup="menu" aria-expanded={open}
        onClick={() => setOpen(value => !value)}>
        {t(LABEL_KEYS[mode])}
        {runningMode && runningMode !== mode && <small>{t('runtimeModeNext')}</small>}
        <IconChevronDownOutlineRegular size={12} />
        {error && <span role="alert" aria-label={error}>!</span>}
      </button>}
      items={(['solo', 'orchestrated'] as const).map(id => ({
        id, label: <span className={css.runtimeModeOption}>{t(LABEL_KEYS[id])}
          <small>{t(id === 'solo' ? 'runtimeModeSoloHelp' : 'runtimeModeOrchestratedHelp')}</small>
        </span>,
      }))}
      selectedId={mode} onSelect={id => void select(id)} />
  )
}
