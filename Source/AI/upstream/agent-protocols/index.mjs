import { SessionId } from '@deepseek-ai/dsh-session'
import { send, readBody } from './local-api.mjs'

const localAddresses = new Set(['127.0.0.1', '::1', '::ffff:127.0.0.1'])
const identity = value => typeof value === 'string' && value.length > 0 && value.length <= 256 && !/[\x00-\x1f]/u.test(value)
const keyOf = ({ provider, model }) => JSON.stringify([provider, model])

export const name = 'heron-ai-agent-protocols'
export const inject = ['webServer', 'connection', 'agents', 'sessionController']

export function apply(ctx) {
  const declarations = new Map()
  const service = {
    register(provider, describe, write) {
      if (declarations.has(provider)) throw Error('会话选项已注册：' + provider)
      const entry = { describe, write }
      declarations.set(provider, entry)
      return () => { if (declarations.get(provider) === entry) declarations.delete(provider) }
    },
    async describe(provider, model, session) {
      const entry = declarations.get(provider)
      return entry ? await entry.describe(model, session) : await ctx.agents.protocolFor(provider)?.sessionOptions?.(model) ?? []
    },
    async state(session, provider) {
      return (await ctx.sessionController.configuration(SessionId(session))).protocolState?.[provider]
    },
    checkpoint(session, provider, state) { return ctx.sessionController.saveProtocolState(SessionId(session), provider, state) },
    async snapshot(session, provider, model) {
      const record = await ctx.sessionController.configuration(SessionId(session))
      return { ...record.sessionOptions?.[keyOf({ provider, model })] }
    },
    // Existing contextual controls can remember an already-confirmed change without writing it remotely again.
    async remember(session, provider, option, value) {
      const record = await ctx.sessionController.configuration(SessionId(session))
      if (record.model?.provider !== provider) return
      const options = await service.describe(provider, record.model.model, session)
      if (!options.some(choice => choice.id === option)) return
      await ctx.sessionController.saveSessionOption(SessionId(session), keyOf(record.model), option, value)
    },
  }
  ctx.provide('agentSessionOptions', service)
  let authenticated
  ctx.inject(['connection.authentication'], auth => {
    authenticated = req => auth.connection.admit(req)
    auth.effect(() => () => { authenticated = undefined })
  })
  ctx.effect(() => ctx.webServer.register({
    path: '/heron-ai-session-options', kind: 'exact',
    async handler(req, res) {
      const admission = authenticated ? authenticated(req) : ctx.connection.admit(req)
      if (admission?.peer?.principal?.kind !== 'owner' || !localAddresses.has(req.socket?.remoteAddress)
        || req.headers['x-dsh-model-remote'] !== undefined || req.headers['sec-fetch-site'] === 'cross-site') return send(res, 403, { error: '会话选项仅对本机用户开放' })
      try {
        if (!['GET', 'POST'].includes(req.method)) return send(res, 405, { error: '请求方法不受支持' })
        if (req.method === 'POST' && req.headers['content-type']?.split(';')[0].trim() !== 'application/json') return send(res, 415, { error: '请求必须使用 JSON' })
        const value = req.method === 'GET' ? Object.fromEntries(new URL(req.url, 'http://localhost').searchParams) : await readBody(req)
        if (![value.session, value.provider, value.model].every(identity)) throw Error('会话选项标识无效')
        const driver = ctx.agents.protocolFor(value.provider)
        const options = await service.describe(value.provider, value.model, value.session)
        const key = keyOf(value)
        if (req.method === 'POST') {
          const option = options.find(option => option.id === value.option)
          if (!option || (option.kind === 'toggle' ? typeof value.value !== 'boolean'
            : !option.values.some(choice => choice.id === value.value))) throw Error('当前路由不支持这个会话选项')
          await declarations.get(value.provider)?.write?.(value.session, value.model, option.id, value.value)
          await ctx.sessionController.saveSessionOption(SessionId(value.session), key, option.id, value.value)
        }
        const selected = await service.snapshot(value.session, value.provider, value.model)
        return send(res, 200, { session: value.session, provider: value.provider, model: value.model,
          protocol: driver?.protocol, options,
          values: Object.fromEntries(options.map(option => [option.id, selected?.[option.id] ?? option.default])),
        })
      } catch (error) {
        return send(res, 400, { error: error.constructor === Error && !error.code && !/[\r\n]/.test(error.message) ? error.message : '读取会话选项失败' })
      }
    },
  }))
}
