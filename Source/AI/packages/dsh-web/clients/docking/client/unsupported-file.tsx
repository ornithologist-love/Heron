import type { ReactNode } from 'react'
import { t } from './locales.ts'
import css from './sidebar.module.css'

export function UnsupportedFile(): ReactNode {
  return (
    <div className={css.editorBinary} role="status">
      <span className={css.editorBinaryNotice}>{t('binaryNoPreview')}</span>
    </div>
  )
}
