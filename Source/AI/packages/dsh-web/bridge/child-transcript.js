// A parent SSE window contains whole rounds (then only the mutable tail). Project
// the selected seat into its own ordered turns without subscribing to sibling chats.
export function childTranscript(data, child, positions) {
  const rounds = []
  let from
  let title
  for (const round of data.rounds) {
    for (const row of round.items) {
      if (row.role !== 'tool' || (row.agent?.thread ?? row.id) !== child) continue
      if (!positions.has(row.id)) positions.set(row.id, positions.size)
      from ??= positions.get(row.id)
      title = row.text
      const items = []
      const agent = row.agent
      if (agent?.assignment) {
        const prefix = agent.operation === 'GroupChat'
          ? `Group Chat · #${agent.seat} · ${agent.round}/${agent.rounds}\n\n` : ''
        items.push({ role: 'user', id: row.id, text: prefix + agent.assignment })
      }
      const text = row.detail ?? ''
      let offset = 0
      for (const item of round.items) {
        if (item.parent !== row.id || !['tool', 'user'].includes(item.role)) continue
        if (item.textOffset > offset && item.textOffset <= text.length) {
          items.push({ role: 'assistant', text: text.slice(offset, item.textOffset) })
          offset = item.textOffset
        }
        items.push(item)
      }
      const running = round.status === 'running' && ['waiting', 'running'].includes(row.status)
      const status = running ? 'running' : row.status === 'interrupted' ? 'cancelled' :
        row.status === 'failed' ? 'failed' : 'completed'
      if (text.length > offset) items.push({ role: 'assistant', text: text.slice(offset) })
      if (status === 'failed') items.push({ role: 'error', text: row.toolOutput ?? '' })
      rounds.push({ id: row.id, originId: round.id, started: row.started ?? round.started, ended: row.ended, status, items })
    }
  }
  if (!rounds.length) return
  const last = rounds.at(-1)
  const descriptor = data.chat.subagentCatalog?.find(item => item.id === child)
  const chat = { ...data.chat, id: child, title: descriptor?.label ?? title, parentSessionId: data.chat.id,
    active: last.status === 'running' ? last.id : null, subagentCatalog: [], canSteer: false, queued: [], steering: [] }
  return { chat, from, rounds, images: data.images }
}
