const limit = 64 * 1024
const bounded = value => String(value ?? '').slice(-limit)
const json = value => value == null ? '' : JSON.stringify(value, null, 2)
const kinds = { commandExecution: 'command', fileChange: 'file', mcpToolCall: 'mcp', dynamicToolCall: 'tool', webSearch: 'tool' }

export function createActivities(report, threadId) {
  const items = new Map()
  const publish = (id, snapshot) => {
    const value = { ...items.get(id), ...snapshot }
    items.set(id, value)
    report({ id: `${threadId}/${id}`, ...value })
  }
  return {
    notification(method, params) {
      if (method === 'item/started' || method === 'item/completed') {
        const item = params.item, kind = kinds[item.type]
        if (!kind) return
        const title = kind === 'command' ? item.command : kind === 'file'
          ? (item.changes ?? []).map(change => change.path).join(', ')
          : kind === 'mcp' ? `${item.server} / ${item.tool}` : item.tool ?? `Web search: ${item.query ?? ''}`
        const detail = kind === 'command' ? item.aggregatedOutput : kind === 'file'
          ? (item.changes ?? []).map(change => `${change.path}\n${change.diff ?? json(change.kind)}`).join('\n\n')
          : json(item.error ?? item.result ?? item.contentItems ?? item.arguments ?? item.action)
        const failed = ['failed', 'declined'].includes(item.status) || item.error != null || (item.exitCode != null && item.exitCode !== 0)
        publish(item.id, { kind, title: bounded(title), status: method === 'item/started' ? (items.get(item.id)?.status === 'waiting' ? 'waiting' : 'running') : failed ? 'failed' : 'completed',
          ...(detail != null ? { detail: bounded(detail) } : {}) })
      } else if (method === 'item/commandExecution/outputDelta' || method === 'item/fileChange/outputDelta') {
        const item = items.get(params.itemId)
        if (!item) return
        const delta = bounded(params.delta)
        item.detail = bounded((item.detail ?? '') + delta)
        report({ id: `${threadId}/${params.itemId}`, detailDelta: delta })
      }
    },
    disconnected(message) { publish('connection', { kind: 'connection', title: message, status: 'failed' }) },
    wait(id, kind, title) { publish(id, { kind, title: bounded(title), status: 'waiting' }) },
    decision(id, accepted) {
      if (items.has(id)) publish(id, { status: accepted ? 'running' : 'failed' })
    },
    interrupt() {
      for (const [id, item] of items) if (item.status === 'running' || item.status === 'waiting') publish(id, { status: 'interrupted' })
    },
  }
}
