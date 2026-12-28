import { useState } from 'react'
import { Button, IconUserOutlineMedium } from '@deepseek-ai/dsh-client-ui-primitives'
import type { HostObservable, InjectFace, PropsLocale, PropsRuntime } from '@deepseek-ai/dsh-client-ui-slots'
import type { AccountUiState } from './account-ui.ts'
import type { AccountKey } from './locales.ts'
import { formatBalance } from './formatBalance.ts'
import css from './AccountSection.module.css'

export interface AccountSectionInjected {
  hooks: { account: HostObservable<AccountUiState> }
  updateKey: (key: string | null) => Promise<string | undefined>
  refreshAccount: () => void
}

export type AccountSectionProps = PropsRuntime<'settings.section'> & PropsLocale<'settings.account'> & InjectFace<AccountSectionInjected>

export function statusKey(code: string | null | undefined): AccountKey {
  if (code === 'invalid-key') return 'invalidKey'
  if (code === 'insufficient-balance') return 'insufficient'
  if (code === 'rate-limited') return 'rateLimited'
  return 'failed'
}

export function AccountSection({ t, useAccount, updateKey, refreshAccount }: AccountSectionProps) {
  const { state, failed } = useAccount(value => value)
  const [key, setKey] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string>()
  const run = async (value: string | null) => {
    setBusy(true)
    setError(undefined)
    try {
      const issue = await updateKey(value)
      if (issue) setError(issue)
      else setKey('')
    } catch { setError('unavailable') }
    finally { setBusy(false) }
  }
  const status = failed ? 'failed' : !state ? 'loading' : state.code ? statusKey(state.code)
    : !state.configured ? 'missing' : state.balance?.isAvailable ? 'available' : 'loading'
  return <section className={css.section} aria-label={t('nav')}>
    <div className={css.card}>
      <div className={css.identity}>
        <span className={css.avatar}><IconUserOutlineMedium size={16} /></span>
        <div className={css.identityCopy}><strong>{t('nav')}</strong><span role="status">{t(status)}</span></div>
      </div>
      <Button variant="outline" onClick={refreshAccount}>{t('refresh')}</Button>
    </div>
    <form className={css.balanceCard} onSubmit={event => { event.preventDefault(); if (!busy && key.trim()) void run(key.trim()) }}>
      <label>{t('key')} <input type="password" aria-label={t('key')} autoComplete="off" spellCheck={false}
        value={key} maxLength={16384} onChange={event => setKey(event.currentTarget.value)} /></label>
      <div className={css.links}>
        <a href="https://platform.deepseek.com/api_keys" target="_blank" rel="noopener noreferrer">{t('getKey')}</a>
        <Button type="submit" variant="primary" disabled={busy || !key.trim()}>{t('save')}</Button>
        {state?.configured && <Button variant="outline" disabled={busy} onClick={() => { void run(null) }}>{t('remove')}</Button>}
      </div>
      {error && <span role="alert">{t(statusKey(error))}</span>}
    </form>
    <div className={css.balanceCard}>
      {state?.balance?.balanceInfos.map((wallet, index) => {
        const symbol = wallet.currency === 'CNY' ? '¥' : '$'
        return <div key={`${wallet.currency}-${index}`}>
          <div className={css.row}><span>{t('balance')} ({wallet.currency})</span><strong>{formatBalance(wallet.totalBalance, symbol)}</strong></div>
          <div className={css.row}><span>{t('granted')}</span><span>{formatBalance(wallet.grantedBalance, symbol)}</span></div>
          <div className={css.row}><span>{t('toppedUp')}</span><span>{formatBalance(wallet.toppedUpBalance, symbol)}</span></div>
        </div>
      })}
      <div className={css.links}>
        <a href="https://platform.deepseek.com/usage" target="_blank" rel="noopener noreferrer">{t('usage')}</a>
        <a href="https://platform.deepseek.com/top_up" target="_blank" rel="noopener noreferrer">{t('topUp')}</a>
      </div>
    </div>
  </section>
}
