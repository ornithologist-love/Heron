import { RemoteStreamCarrierError } from '@gateway/stream-client.ts'
import { accountChanges } from './api.js'

export function installAccount(host) {
  if (!host.info.deepSeekAccount) return
  const rpc = action => async (...args) => {
    try { return { ok: true, value: await action(...args) } }
    catch (error) { return { ok: false, error: { code: error.code ?? 'unavailable', message: 'DeepSeek account request failed.' } } }
  }
  async function key(value) {
    await host.api('account/key', value == null ? undefined : { key: value }, value == null ? 'DELETE' : 'PUT')
    await host.refresh()
    host.credentialsChanged('deepseek')
    return null
  }
  host.remote.account = {
    getState: rpc(() => host.api('account/state')),
    setKey: rpc(value => key(value)),
    clearKey: rpc(() => key(null)),
    async *watch(signal) {
      try { yield* accountChanges(signal) }
      catch { /* The supervisor handles reconnects, without logging upstream data. */ }
      if (!signal.aborted) throw new RemoteStreamCarrierError('DeepSeek account stream disconnected')
    },
  }
}
