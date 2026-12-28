import { useState } from 'react'
import { Button, IconCloseOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import type { HostObservable, InjectFace, PropsLocale, PropsRuntime } from '@deepseek-ai/dsh-client-ui-slots'
import type { AccountUiState } from '@deepseek-ai/dsh-client-ui-settings-account/client'
import type { NotificationKey } from './locales.ts'
import css from './AccountNotifications.module.css'

interface NoticeOperations {
  hooks: { account: HostObservable<AccountUiState> }
  isDismissed: (id: string) => boolean
  dismiss: (id: string) => void
}
type NoticeProps = InjectFace<NoticeOperations> & PropsLocale<'account.notifications'> & { openAccount: () => void }

declare module '@deepseek-ai/dsh-client-ui-slots' {
  interface LocaleNamespaceMap { 'account.notifications': NotificationKey }
}

export function AccountNotifications({ useAccount, openAccount, isDismissed, dismiss, t }: NoticeProps) {
  const state = useAccount(value => value.state)
  const [dismissed, setDismissed] = useState<string>()
  const id = state?.notice
  if (!id || id === dismissed || isDismissed(id)) return null
  return <aside className={css.card}>
    <div className={css.copy} role="status">{t(state?.code === 'invalid-key' ? 'invalidKey' : 'insufficient')}</div>
    <div className={css.actions}><Button size="sm" onClick={openAccount}>{t('account')}</Button></div>
    <button type="button" className={css.close} aria-label={t('close')} onClick={() => { dismiss(id); setDismissed(id) }}>
      <IconCloseOutlineRegular size={10} />
    </button>
  </aside>
}

export function HostedAccountNotifications(props: NoticeProps & PropsRuntime<'shell.overlay'>) {
  return <div className={css.hosted}><AccountNotifications {...props} /></div>
}
