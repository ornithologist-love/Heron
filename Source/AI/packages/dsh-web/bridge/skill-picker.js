export const skillRequest = name => '请加载并使用技能 ' + name + '。'

export const fleetSkill = (host, model) => host.fleet && model?.externalProtocol !== 'ag-ui' ? {
  name: 'fleet-skill', description: host.fleet.t('skill'), input: { hint: host.fleet.t('skillInput'), attachments: true },
} : undefined

export function installSkillPicker(ctx, host) {
  const source = sessionId => {
    const context = host.skillContext(sessionId)
    if (!context) return undefined
    const { chat, model } = context
    const fleet = fleetSkill(host, model)
    if (model?.externalProtocol) return model.agentCommands || fleet ? { key: chat.model, chat: chat.id, model, fleet } : undefined
    return host.info.skills || fleet ? { key: chat.model, fleet } : undefined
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
          const fleet = active.fleet
          const builtins = fleet ? [{ id: fleet.name, label: '/' + fleet.name, detail: fleet.description,
            group: { name: 'fleet', label: 'Fleet' }, native: true, sourceKey: active.key }] : []
          const fallback = error => { if (signal?.aborted || !fleet) throw error; return [] }
          if (active.model) {
            if (!active.model.agentCommands) return builtins
            const rows = await host.api('chats/' + encodeURIComponent(active.chat) + '/commands?interactive=true', undefined, 'GET', signal).catch(fallback)
            return builtins.concat(rows.filter(row => row.name !== 'skills' && row.name !== fleet?.name).map(row => ({ id: row.name, label: '/' + row.name, detail: row.description,
              group: { name: 'native', label: (active.model.providerName ?? active.model.provider) +
                (active.model.externalProtocol === 'codex' ? ' · 原生技能' : ' · 原生命令') },
              native: true, sourceKey: active.key })))
          }
          if (!host.info.skills) return builtins
          const rows = await host.api('skills', undefined, 'GET', signal).catch(fallback)
          return builtins.concat(rows.filter(row => row.name !== fleet?.name).map(row => ({ id: row.name, label: row.name, detail: row.description,
            group: row.personal ? { name: 'personal', label: '个人技能' } : row.package
              ? { name: 'package:' + row.package, label: row.package } : { name: 'local', label: '本机技能' }, sourceKey: active.key })))
        },
        onSelect(option, { sessionId }) {
          if (source(sessionId)?.key !== option.sourceKey) throw Error('执行器已切换，请重新打开技能列表。')
        },
        replacementText: option => option.native ? '/' + option.id + ' ' : skillRequest(option.id) + '\n',
      },
    }), 'local skill picker')
  })
}
