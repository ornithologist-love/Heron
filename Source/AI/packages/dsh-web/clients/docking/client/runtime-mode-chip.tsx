/**
 * The read-only runtime-mode chip the desktop workbench shows in the active
 * session tab's action area. The native conversation header labels the same
 * projection; the workbench replaces that header, so the strip carries it.
 */
import type { RuntimeMode } from './runtime-mode.ts'
import { t, type CopyKey } from './locales.ts'
import css from './sidebar.module.css'

const LABEL_KEYS: Record<RuntimeMode, CopyKey> = {
  solo: 'runtimeModeSolo',
  orchestrated: 'runtimeModeOrchestrated',
}

/**
 * Render the current session's runtime mode.
 * @param mode - the session's mode, or undefined when none is published.
 * @returns the chip, or null when the session publishes no runtime mode.
 */
export function RuntimeModeChip({ mode }: { mode: RuntimeMode | undefined }) {
  if (mode === undefined) return null
  return (
    <span className={css.runtimeModeChip} data-runtime-mode={mode} title={t('runtimeModeHint')}>
      {t(LABEL_KEYS[mode])}
    </span>
  )
}
