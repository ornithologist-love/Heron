export const skillRequest = name => '请加载并使用技能 ' + name + '。'

export function installSkillPicker(ctx, host) {
  const source = sessionId => {
    const context = host.skillContext(sessionId)
    if (!context) return undefined
    const { chat, model } = context
    if (model?.externalProtocol) return model.agentCommands ? { key: chat.model, chat: chat.id, model } : undefined
    return host.info.skills ? { key: chat.model } : undefined
  }
  ctx.inject(['commandUi', 'sessions'], scope => {
    const { commandUi, sessions } = scope
    scope.effect(() => commandUi.decorate({
      name: 'skills',
      available: ({ sessionId }) => sessions.subagentAddress(sessionId) === undefined && source(sessionId) !== undefined,
      ui: {
        kind: 'popupSelect',
        searchLabels: () => ({ placeholder: '搜索技能', empty: '当前执行器未报告可用技能或命令', noResults: '没有匹配的技能或命令' }),
        async options({ sessionId }, signal) {
          const active = source(sessionId)
          if (!active) return []
          if (active.model) {
            const rows = await host.api('chats/' + encodeURIComponent(active.chat) + '/commands?interactive=true', undefined, 'GET', signal)
            return rows.filter(row => row.name !== 'skills').map(row => ({ id: row.name, label: '/' + row.name, detail: row.description,
              group: { name: 'native', label: (active.model.providerName ?? active.model.provider) +
                (active.model.externalProtocol === 'codex' ? ' · 原生技能' : ' · 原生命令') },
              native: true, sourceKey: active.key }))
          }
          const rows = await host.api('skills', undefined, 'GET', signal)
          return rows.map(row => ({ id: row.name, label: row.name, detail: row.description,
            group: row.personal ? { name: 'personal', label: '个人技能' } : row.package
              ? { name: 'package:' + row.package, label: row.package } : { name: 'local', label: '本机技能' }, sourceKey: active.key }))
        },
        onSelect(option, { sessionId }) {
          if (source(sessionId)?.key !== option.sourceKey) throw Error('执行器已切换，请重新打开技能列表。')
        },
        replacementText: option => option.native ? '/' + option.id + ' ' : skillRequest(option.id) + '\n',
      },
    }), 'local skill picker')
  })
}
