const replyEvent = 'heron-ai-archive-picked'

export function installArchivedPicker(ctx, host, webview = globalThis.chrome?.webview, enabled = globalThis.dshDesktop?.archivePicker) {
  if (!webview?.postMessage || !host.info.localPicker || !enabled) return
  ctx.inject(['commandUi', 'conversation', 'sessions'], scope => {
    const { commandUi, conversation, sessions } = scope
    let pending
    const canPick = id => host.info.chats.some(chat => chat.id === id && !chat.archived)

    function receive({ data }) {
      if (data?.event !== replyEvent || !pending || data.requestId !== pending.requestId) return
      const { id, binding, input } = pending
      pending = undefined
      if (sessions.binding(id) !== binding || !canPick(id)) return
      if (data.error) { input.notify('error', data.error); return }
      if (typeof data.fileName !== 'string' || typeof data.markdown !== 'string') return
      if (['adjudicating', 'submitting'].includes(input.state.getSnapshot().phase)) {
        input.notify('error', '当前对话正在发送，请稍后再选择会话。')
        return
      }
      const file = new File([data.markdown], data.fileName, { type: 'text/markdown' })
      const drafts = conversation.createDrafts(id, [file], false)
      if (!input.addAttachments(drafts.map(draft => draft.id))) {
        conversation.releaseDraftAttachments(drafts)
        input.notify('error', '当前对话暂时不能添加附件，请重试。')
      }
    }

    scope.effect(() => {
      webview.addEventListener('message', receive)
      return () => { pending = undefined; webview.removeEventListener('message', receive) }
    }, 'Personal archive picker messages')
    scope.effect(() => commandUi.register({
      name: 'archived',
      label: () => '附加历史会话',
      available: ({ sessionId }) => canPick(sessionId),
      ui: { kind: 'action', run({ sessionId: id }) {
        const binding = sessions.binding(id)
        if (pending || !binding || !canPick(id)) return
        const requestId = crypto.randomUUID()
        const input = conversation.input.for(binding.ctx)
        pending = { requestId, id, binding, input }
        try { webview.postMessage({ event: 'heron-ai-pick-archive', requestId }) }
        catch {
          pending = undefined
          input.notify('error', '无法打开会话归档。')
        }
      } },
    }), 'Personal archive slash action')
  })
}
