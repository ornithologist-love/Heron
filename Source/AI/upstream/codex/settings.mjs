import { send, readBody } from '@common/agent-protocols/local-api'

const localAddresses = new Set(['127.0.0.1', '::1', '::ffff:127.0.0.1'])

export function registerSettings(ctx, provider) {
  let authenticated
  ctx.inject(['connection.authentication'], auth => {
    authenticated = req => auth.connection.admit(req)
    auth.effect(() => () => { authenticated = undefined })
  })
  ctx.effect(() => ctx.webServer.register({ path: '/heron-ai-codex', kind: 'exact', async handler(req, res) {
    const admission = authenticated ? authenticated(req) : ctx.connection.admit(req)
    if (admission?.peer?.principal?.kind !== 'owner' || !localAddresses.has(req.socket?.remoteAddress)
      || req.headers['x-dsh-model-remote'] !== undefined || req.headers['sec-fetch-site'] === 'cross-site') return send(res, 403, { error: 'Codex 账号设置仅对本机用户开放' })
    try {
      if (req.method === 'GET') return send(res, 200, await provider.status())
      if (req.method !== 'POST') return send(res, 405, { error: '请求方法不受支持' })
      if (req.headers['content-type']?.split(';')[0].trim() !== 'application/json') return send(res, 415, { error: '请求必须使用 JSON' })
      const { action, requestId } = await readBody(req)
      if (!['login', 'cancelLogin', 'logout', 'refresh', 'reset'].includes(action)) throw Error('未知 Codex 操作')
      if (action === 'reset' && (typeof requestId !== 'string' || !/^[a-zA-Z0-9-]{16,128}$/.test(requestId))) throw Error('重置请求标识无效')
      return send(res, 200, { result: await provider[action](requestId) })
    } catch (error) {
      return send(res, 400, { error: error.constructor === Error && !error.code && !/[\r\n]/.test(error.message)
        ? error.message : 'Codex 操作失败，请检查本机 CLI 与登录状态' })
    }
  } }))
}
