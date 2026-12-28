export const feedbackCommand = {
  definitionId: '@deepseek-ai/dsh-command-feedback', name: 'feedback', description: '记录会话反馈',
  input: { hint: '反馈详情', attachments: false },
}

export function installFeedback(host, chats, rpc) {
  host.feedbackAvailable = id => host.info.feedbackSupported === true && chats.get(id)?.feedbackSupported === true
  if (!host.info.feedbackSupported) return

  const call = (suffix, method) => rpc(({ sessionId, ...input }) => {
    if (!host.feedbackAvailable(sessionId)) return { ok: false, error: { code: 'session-not-found', sessionId } }
    return host.api('chats/' + encodeURIComponent(sessionId) + '/feedback' + suffix,
      method === 'GET' ? undefined : input, method)
  })
  host.remote.sessionFeedback = { record: call('', 'POST') }
  host.remote.messageFeedback = {
    list: call('/messages', 'GET'),
    put: call('/messages', 'PUT'),
    delete: call('/messages/retract', 'POST'),
  }
}
