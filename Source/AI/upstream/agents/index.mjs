import { send, readBody } from '@common/agent-protocols/local-api'
import { agentIds, checkAgent, installOrUpdate, isAgent } from './cli.mjs'
import { previewMigration, applyMigration } from '../../tools/agent-migration/migration.mjs'

export const name = 'heron-ai-agent-tools'
export const inject = ['webServer', 'connection']
const route = '/heron-ai-agent-tools'
const localAddresses = new Set(['127.0.0.1', '::1', '::ffff:127.0.0.1'])
const routes = { codex: 'codex-native', cursor: 'acp-cursor', agy: 'acp-antigravity-acp' }

export function apply(ctx) {
  const installing = new Set()
  let applying = false
  let authenticated
  ctx.inject(['connection.authentication'], auth => {
    authenticated = req => auth.connection.admit(req)
    auth.effect(() => () => { authenticated = undefined })
  })

  ctx.effect(() => ctx.webServer.register({
    path: route,
    kind: 'exact',
    async handler(req, res) {
      const admission = authenticated ? authenticated(req) : ctx.connection.admit(req)
      if (admission?.peer?.principal?.kind !== 'owner' || !localAddresses.has(req.socket?.remoteAddress)
        || req.headers['x-dsh-model-remote'] !== undefined || req.headers['sec-fetch-site'] === 'cross-site') {
        send(res, 403, { error: 'Agent 工具仅对本机用户开放' })
        return
      }
      try {
        const query = new URL(req.url, 'http://localhost').searchParams
        if (req.method === 'GET') {
          const refresh = query.get('refresh') === '1'
          const states = await Promise.all(agentIds.map(id => checkAgent(id, { force: refresh })))
          if (refresh) {
            for (const id of agentIds) ctx.emit('llm/models-updated', routes[id])
          }
          return send(res, 200, { states })
        }
        if (req.method !== 'POST') return send(res, 405, { error: '请求方法不受支持' })
        if (req.headers['content-type']?.split(';')[0].trim() !== 'application/json') {
          return send(res, 415, { error: '请求必须使用 JSON' })
        }
        const body = await readBody(req)
        if (body.action === 'install') {
          if (!isAgent(body.agent)) throw Error('未知 Agent')
          if (installing.has(body.agent)) return send(res, 409, { error: '该 Agent 正在安装或更新' })
          installing.add(body.agent)
          try {
            const state = await installOrUpdate(body.agent)
            ctx.get('quota')?.invalidate(body.agent)
            ctx.emit('llm/models-updated', routes[body.agent])
            return send(res, 200, state)
          }
          catch (error) {
            // A subprocess error includes the command, stderr and the absolute profile path.
            const message = error.code ? '安装程序执行失败，请检查本机 CLI 的安装渠道及系统权限' : error.message
            return send(res, 400, { error: message })
          } finally { installing.delete(body.agent) }
        }
        if (body.action === 'preview') return send(res, 200, { rows: await previewMigration(body) })
        if (body.action === 'apply') {
          if (applying) return send(res, 409, { error: '另一次迁移正在进行' })
          applying = true
          try { return send(res, 200, await applyMigration(body)) }
          finally { applying = false }
        }
        throw Error('未知操作')
      } catch (error) {
        // Parsers and filesystem exceptions may include config text or user paths.
        const safe = error.constructor === Error && !error.code && !/[\r\n]/.test(error.message)
        return send(res, 400, { error: safe ? error.message : '读取 Agent 配置失败，请检查文件格式或本机权限' })
      }
    },
  }))
}
