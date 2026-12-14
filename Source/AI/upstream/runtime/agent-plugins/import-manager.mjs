// The old host owns the preview lifetime. The offline tool owns normalization.
import { randomUUID } from 'node:crypto'
import fs from 'node:fs/promises'
import path from 'node:path'
import { discoverAgentPluginCandidates } from '../../../tools/agent-plugins/import-adapters.mjs'
import { AgentPluginImportError } from '../../../tools/agent-plugins/import-files.mjs'
import { stageAgentPlugin, selectComponents, validatePackage } from '../../../tools/agent-plugins/import-manager.mjs'

const previewLifetime = 10 * 60_000
const previewSlots = 4
const fail = message => { throw new AgentPluginImportError(message) }

export function createAgentPluginImporter(ctx, home, activate, { homeDir } = {}) {
  const pending = new Map()
  let preparing = 0
  function take(id) {
    const item = pending.get(id)
    if (!item) return
    clearTimeout(item.expiry)
    pending.delete(id)
    return item
  }
  async function discard(id) {
    const item = take(id)
    if (item) await fs.rm(item.staging, { recursive: true, force: true })
  }
  ctx.effect(() => () => {
    for (const id of pending.keys()) void discard(id).catch(() => {})
  })

  return {
    discover: source => discoverAgentPluginCandidates(source, { homeDir }),
    async preview(input) {
      if (pending.size + preparing >= previewSlots) fail('待确认的导入太多，请先取消或完成已有预览。')
      preparing++
      let staging
      try {
        await fs.mkdir(home, { recursive: true })
        staging = await fs.mkdtemp(path.join(home, '.agent-plugin-import-'))
        const item = await stageAgentPlugin(input, staging, homeDir)
        const id = randomUUID()
        const expiry = setTimeout(() => void discard(id).catch(() => {}), previewLifetime)
        expiry.unref()
        pending.set(id, { ...item, expiry })
        return { id, ...structuredClone(item.preview) }
      } catch (error) {
        if (staging) await fs.rm(staging, { recursive: true, force: true })
        throw error
      } finally { preparing-- }
    },
    async commit({ id, serverIds, skillNames, allowStdio }) {
      const current = pending.get(id)
      if (!current) fail('导入预览已过期，请重新选择文件。')
      if (allowStdio !== true && current.preview.servers.some(server => server.command && serverIds.includes(server.id))) {
        fail('请先确认将运行的 stdio 命令。')
      }
      const item = take(id)
      try {
        await selectComponents(item, serverIds, skillNames)
        const { plugin } = await validatePackage(item.directory, item.staging)
        await activate(item.directory, plugin.name)
      } finally {
        await fs.rm(item.staging, { recursive: true, force: true })
      }
    },
    discard,
  }
}
