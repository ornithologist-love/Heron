import React, { useEffect, useState } from 'react'
import { installModelMarks } from './ModelMarks.jsx'
import styles from '../client-ui-settings-models/client/ModelsSection.module.css'

function Login({ host, provider }) {
  const [status, update] = useState({})
  const channel = host.info.models.find(m => m.provider === provider)
  const path = 'models/' + channel.id + '/login'
  const sync = async () => {
    await host.refresh()
    host.credentialsChanged(provider)
    update({})
  }
  useEffect(() => {
    if (!status.id) return
    const stop = new AbortController()
    let timer
    async function poll() {
      try {
        const result = await host.api(path + '/' + status.id, {}, 'POST', stop.signal)
        if (result.signedIn) return await sync()
        if (!stop.signal.aborted) timer = setTimeout(poll, 3000)
      } catch (e) {
        if (!stop.signal.aborted) update({ error: e.message })
      }
    }
    timer = setTimeout(poll, 3000)
    return () => { stop.abort(); clearTimeout(timer) }
  }, [status.id, path])
  async function act(clear) {
    update({ busy: true })
    try {
      if (clear) {
        await host.api(path, undefined, 'DELETE')
        await sync()
      } else {
        const login = await host.api(path, {})
        update(login)
        window.open(login.url, '_blank', 'noopener,noreferrer')
      }
    } catch (e) { update({ error: e.message }) }
  }
  return <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 8 }}>
    <button type="button" className={styles.secondaryButton} disabled={status.busy}
      onClick={() => status.url ? window.open(status.url, '_blank', 'noopener,noreferrer') : act(false)}>
      {status.url ? '重新打开登录页' : channel.loginLabel}
    </button>
    <button type="button" className={styles.secondaryButton} disabled={status.busy || !channel.signedIn && !status.id}
      onClick={() => status.id ? update({}) : act(true)}>{status.id ? '取消' : '清除 ' + channel.loginLabel}</button>
    {status.error && <span role="alert">{status.error}</span>}
  </div>
}

export const inject = ['managedHost', 'slots', 'sessions']
export function apply(ctx) {
  const host = ctx.managedHost
  installModelMarks(ctx)
  ctx.slots.inject('settings.models.provider-card', () => ctx.slots.register({
    name: 'settings.models.provider-card', key: 'llm-pi-ai',
  }, ({provider}) => {
    const id = provider.provider
    const entry = host.info.models.find(m => m.provider === id) ?? host.info.channels.find(m => m.provider === id)
    if (!entry) return null
    const url = entry.helpUrl
    return <>
      {entry.offer && <span style={{ fontSize: 13, lineHeight: '20px', fontWeight: 500, color: 'var(--dsw-alias-button-primary-fill, #00ad69)' }}>{entry.offer}</span>}
      {entry.loginLabel && <Login host={host} provider={id} />}
      {url?.startsWith('https://') && <span style={{ fontSize: 13, lineHeight: '20px', color: 'var(--dsw-alias-label-secondary)' }}>
        没有 Token？前往 <a href={url} target="_blank" rel="noopener noreferrer"
          onClick={event => { event.preventDefault(); window.open(url, '_blank', 'noopener,noreferrer') }}
          style={{ color: 'var(--dsw-alias-button-primary-fill, #00ad69)' }}>{entry.providerName} API Keys</a> 获取。
      </span>}
    </>
  }))
}
