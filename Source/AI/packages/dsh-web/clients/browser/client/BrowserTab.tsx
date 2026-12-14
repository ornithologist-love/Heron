import { useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore, type FormEvent, type ReactNode } from 'react'
import {
  IconChevronLeftOutlineRegular, IconChevronRightOutlineRegular, IconCloseOutlineRegular,
  IconLinkOutlineRegular, IconRefreshOutlineRegular, IconRightUpOutlineRegular,
} from '@deepseek-ai/dsh-client-ui-primitives'
import type { TranslateNS } from '@deepseek-ai/dsh-client-ui-slots'
import type { BrowserPage } from './browser-page.ts'
import { mountNativeViewport } from './native-viewport.ts'
import styles from './Browser.module.css'

interface BrowserTabProps {
  page: BrowserPage
  visible: boolean
  t: TranslateNS<'commonBrowser'>
}

export function BrowserTab({ page, visible, t }: BrowserTabProps): ReactNode {
  const state = useSyncExternalStore(page.subscribe, page.getSnapshot)
  const viewport = useRef<HTMLDivElement>(null)
  const [draft, setDraft] = useState<{ url: string; value: string }>()
  const address = draft?.url === state.url ? draft.value : state.url

  useLayoutEffect(() => {
    if (viewport.current === null) return
    return mountNativeViewport(viewport.current, page.tabId, page.bridge)
  }, [page])

  useEffect(() => {
    if (visible) page.start()
  }, [page, visible])

  const submit = (event: FormEvent): void => {
    event.preventDefault()
    if (page.navigate(address)) setDraft(undefined)
  }
  const external = (): void => { window.open(state.url, '_blank', 'noopener,noreferrer') }

  return (
    <div className={styles.root}>
      <form className={styles.toolbar} onSubmit={submit}>
        <button type="button" className={styles.tool} aria-label={t('back')} title={t('back')}
          disabled={!state.canGoBack} onClick={() => page.command('goBack')}><IconChevronLeftOutlineRegular /></button>
        <button type="button" className={styles.tool} aria-label={t('forward')} title={t('forward')}
          disabled={!state.canGoForward} onClick={() => page.command('goForward')}><IconChevronRightOutlineRegular /></button>
        {state.loading
          ? <button type="button" className={styles.tool} aria-label={t('stop')} title={t('stop')}
              onClick={() => page.command('stop')}><IconCloseOutlineRegular /></button>
          : <button type="button" className={styles.tool} aria-label={t('reload')} title={t('reload')}
              disabled={!state.url} onClick={() => page.command('reload')}><IconRefreshOutlineRegular /></button>}
        <div className={styles.addressBox}>
          <input
            className={styles.address} value={address} autoComplete="off" spellCheck={false}
            aria-label={t('address.placeholder')} placeholder={t('address.placeholder')}
            onChange={event => setDraft({ url: state.url, value: event.currentTarget.value })}
          />
          <button className={`${styles.tool} ${styles.addressGo}`} type="submit"
            aria-label={t('go')} title={t('go')}><IconLinkOutlineRegular /></button>
        </div>
        <button type="button" className={styles.tool} aria-label={t('external')} title={t('external')}
          disabled={!state.url} onClick={external}><IconRightUpOutlineRegular size={14} /></button>
      </form>
      {state.addressError && <div className={styles.failure} role="alert">{t(`error.${state.addressError}`)}</div>}
      <div className={styles.content}>
        <div className={styles.viewport} ref={viewport} data-native-browser-viewport={page.tabId}
          data-browser-hidden={visible && state.url && !state.error ? undefined : ''} />
        {state.error
          ? <div className={styles.notice} role="alert">{t('load.failed.detail', state.error)}</div>
          : !state.url && <div className={styles.notice}>{state.loading ? t('loading') : t('start')}</div>}
      </div>
    </div>
  )
}
