window.__ModuleLoader__.load({
  id: '@common/agents',
  factory: require => {
    const React = require('react')
    const { AgentQuota } = require('@common/quota')
    const { Button, StateDot, IconAgentPresetOutlineRegular, IconRefreshOutlineRegular, IconChevronDownOutlineRegular, IconCheckOutlineRegular } =
      require('@deepseek-ai/dsh-client-ui-primitives')
    const { createElement: h, useEffect, useRef, useState } = React
    const names = { codex: 'Codex', cursor: 'Cursor', agy: 'Antigravity' }
    const logos = {
      codex: { d: 'M8.086.457a6.105 6.105 0 013.046-.415c1.333.153 2.521.72 3.564 1.7a.117.117 0 00.107.029c1.408-.346 2.762-.224 4.061.366l.063.03.154.076c1.357.703 2.33 1.77 2.918 3.198.278.679.418 1.388.421 2.126a5.655 5.655 0 01-.18 1.631.167.167 0 00.04.155 5.982 5.982 0 011.578 2.891c.385 1.901-.01 3.615-1.183 5.14l-.182.22a6.063 6.063 0 01-2.934 1.851.162.162 0 00-.108.102c-.255.736-.511 1.364-.987 1.992-1.199 1.582-2.962 2.462-4.948 2.451-1.583-.008-2.986-.587-4.21-1.736a.145.145 0 00-.14-.032c-.518.167-1.04.191-1.604.185a5.924 5.924 0 01-2.595-.622 6.058 6.058 0 01-2.146-1.781c-.203-.269-.404-.522-.551-.821a7.74 7.74 0 01-.495-1.283 6.11 6.11 0 01-.017-3.064.166.166 0 00.008-.074.115.115 0 00-.037-.064 5.958 5.958 0 01-1.38-2.202 5.196 5.196 0 01-.333-1.589 6.915 6.915 0 01.188-2.132c.45-1.484 1.309-2.648 2.577-3.493.282-.188.55-.334.802-.438.286-.12.573-.22.861-.304a.129.129 0 00.087-.087A6.016 6.016 0 015.635 2.31C6.315 1.464 7.132.846 8.086.457zm-.804 7.85a.848.848 0 00-1.473.842l1.694 2.965-1.688 2.848a.849.849 0 001.46.864l1.94-3.272a.849.849 0 00.007-.854l-1.94-3.393zm5.446 6.24a.849.849 0 000 1.695h4.848a.849.849 0 000-1.696h-4.848z', fill: 'currentColor', evenodd: true },
      cursor: { d: 'M22.106 5.68L12.5.135a.998.998 0 00-.998 0L1.893 5.68a.84.84 0 00-.419.726v11.186c0 .3.16.577.42.727l9.607 5.547a.999.999 0 00.998 0l9.608-5.547a.84.84 0 00.42-.727V6.407a.84.84 0 00-.42-.726zm-.603 1.176L12.228 22.92c-.063.108-.228.064-.228-.061V12.34a.59.59 0 00-.295-.51l-9.11-5.26c-.107-.062-.063-.228.062-.228h18.55c.264 0 .428.286.296.514z', fill: 'currentColor', evenodd: true },
      agy: { d: 'M21.751 22.607c1.34 1.005 3.35.335 1.508-1.508C17.73 15.74 18.904 1 12.037 1 5.17 1 6.342 15.74.815 21.1c-2.01 2.009.167 2.511 1.507 1.506 5.192-3.517 4.857-9.714 9.715-9.714 4.857 0 4.522 6.197 9.714 9.715z', fill: '#3186ff', evenodd: true },
    }
    const Logo = id => {
      const spec = logos[id]
      if (!spec) return null
      return h('svg', { width: 16, height: 16, viewBox: '0 0 24 24', fill: spec.fill, fillRule: spec.evenodd ? 'evenodd' : undefined,
        style: { flex: 'none' }, 'aria-hidden': 'true' },
        h('path', { d: spec.d, clipRule: spec.evenodd ? 'evenodd' : undefined }))
    }
    const css = `
.heron-agent-tools{display:flex;flex-direction:column;gap:20px;max-width:720px;width:100%;min-width:0;font-size:13px;line-height:20px;color:var(--dsw-alias-label-primary)}
.heron-agent-tools>[data-slot]{display:flex;flex-direction:column;gap:12px}
.heron-agent-tools>[data-slot]:empty{display:none}
.heron-agent-tools *{box-sizing:border-box}
.heron-agent-tools p{margin:0;font-size:12px;line-height:18px;color:var(--dsw-alias-label-tertiary);overflow-wrap:anywhere}
.heron-agent-tools .cli-row{display:flex;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:8px 12px;padding-top:10px;border-top:.5px solid var(--dsw-alias-border-l2)}
.heron-agent-tools .cli-status{display:inline-flex;align-items:center;gap:8px;min-width:0;flex:1}
.heron-agent-tools .meta{flex:1;min-width:140px;color:var(--dsw-alias-label-secondary);font-size:12px;line-height:18px;overflow-wrap:anywhere}
.heron-agent-tools .field{display:inline-flex;align-items:center;gap:8px}
.heron-agent-tools .field-label{color:var(--dsw-alias-label-secondary);font-size:12px;line-height:18px;font-weight:500;white-space:nowrap}
.heron-agent-tools .ws-select{position:relative;display:inline-flex}
.heron-agent-tools .ws-trigger{display:inline-flex;align-items:center;justify-content:space-between;gap:8px;min-width:128px;max-width:220px;height:28px;padding:0 10px;border-radius:var(--dsw-radius-sm,6px);border:1px solid var(--dsw-alias-border-l3,rgba(127,127,127,.26));background:var(--dsw-alias-bg-layer-2,transparent);color:var(--dsw-alias-label-primary);font:inherit;font-size:12px;line-height:18px;cursor:pointer;transition:background .12s ease,border-color .12s ease}
.heron-agent-tools .ws-trigger:hover:not(:disabled){background:var(--dsw-alias-interactive-bg-hover,rgba(127,127,127,.12));border-color:var(--dsw-alias-border-l2,rgba(127,127,127,.36))}
.heron-agent-tools .ws-trigger:disabled{opacity:.5;cursor:default}
.heron-agent-tools .ws-trigger-text{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.heron-agent-tools .ws-menu{position:absolute;top:calc(100% + 4px);right:0;z-index:80;min-width:100%;max-width:260px;max-height:240px;overflow-y:auto;padding:4px;border-radius:var(--dsw-radius-md,8px);border:1px solid var(--dsw-alias-border-l3,rgba(127,127,127,.26));background:var(--dsw-alias-bg-layer-2,Canvas);box-shadow:0 8px 24px rgba(0,0,0,.28);display:flex;flex-direction:column;gap:2px}
.heron-agent-tools .ws-option{display:flex;align-items:center;justify-content:space-between;gap:8px;width:100%;padding:6px 8px;border:0;border-radius:6px;background:transparent;color:var(--dsw-alias-label-primary);font:inherit;font-size:12px;line-height:18px;text-align:left;cursor:pointer}
.heron-agent-tools .ws-option:hover{background:var(--dsw-alias-interactive-bg-hover,rgba(127,127,127,.12))}
.heron-agent-tools .ws-option[aria-selected="true"]{background:var(--dsw-alias-interactive-bg-hover,rgba(127,127,127,.16));font-weight:500}
.heron-agent-tools .ws-option-label{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.heron-agent-tools .actions{display:flex;align-items:center;flex-wrap:wrap;gap:8px}
.heron-agent-tools [role="alert"]{color:var(--dsw-alias-state-error-primary)}
    `

    function WorkspaceSelect({ workspaces, value, disabled, onChange }) {
      const [open, setOpen] = useState(false)
      const rootRef = useRef(null)
      const current = workspaces.find(w => w.id === value) ?? workspaces[0]
      useEffect(() => {
        if (!open) return
        const onPointer = event => { if (rootRef.current && !rootRef.current.contains(event.target)) setOpen(false) }
        const onKey = event => { if (event.key === 'Escape') setOpen(false) }
        document.addEventListener('pointerdown', onPointer)
        document.addEventListener('keydown', onKey)
        return () => { document.removeEventListener('pointerdown', onPointer); document.removeEventListener('keydown', onKey) }
      }, [open])
      return h('div', { ref: rootRef, className: 'ws-select' },
        h('button', {
          type: 'button', className: 'ws-trigger', disabled,
          'aria-haspopup': 'listbox', 'aria-expanded': open,
          onClick: () => setOpen(v => !v),
        },
        h('span', { className: 'ws-trigger-text' }, current?.name ?? ''),
        h(IconChevronDownOutlineRegular, { size: 12, style: { flex: 'none', opacity: 0.7 } })),
        open && h('div', { className: 'ws-menu', role: 'listbox' },
          ...workspaces.map(w => {
            const active = w.id === current?.id
            return h('button', {
              key: w.id, type: 'button', role: 'option', className: 'ws-option', 'aria-selected': active,
              onClick: () => { onChange(w.id); setOpen(false) },
            },
            h('span', { className: 'ws-option-label' }, w.name),
            active && h(IconCheckOutlineRegular, { size: 12, style: { flex: 'none' } }))
          })))
    }

    function AgentTools({ host, sessions, uiWorkspace, text, renderSlot, close }) {
      const { models, workspaces, chats } = host.info
      const externalModels = models.filter(model => model.externalProtocol)
      const group = model => model.externalRoute || ['codex', 'cursor', 'agy'].includes(model.provider) ? model.provider : model.model
      const agents = []
      const seenAgents = new Set()
      for (const model of externalModels) {
        const key = group(model)
        if (seenAgents.has(key)) continue
        seenAgents.add(key)
        agents.push({ key, model })
      }
      const selected = uiWorkspace.selection.getSnapshot().sessionId
      const current = chats.find(chat => chat.id === selected)
      const [target, setTarget] = useState(() => workspaces.find(w => w.path === current?.workspace)?.id)
      const workspace = workspaces.find(w => w.id === target) ?? workspaces[0]
      const [busy, setBusy] = useState('')
      const [status, setStatus] = useState('')
      const [error, setError] = useState('')
      const run = async (label, operation) => {
        setBusy(label); setError(''); setStatus('')
        try { await operation() }
        catch (failure) { setError(failure.message) }
        finally { setBusy('') }
      }
      const open = id => { uiWorkspace.openSession(id); close() }
      const create = agent => run(text('正在创建…', 'Creating…'), async () => {
        if (!workspace) return
        const chat = await host.api('chats', { workspace: workspace.id, model: agent.id, readOnly: true })
        await host.refresh()
        await sessions.refresh()
        open(chat.id)
      })
      const disabled = Boolean(busy)
      return h('div', { className: 'heron-agent-tools', 'aria-busy': disabled }, h('style', null, css),
        h(AgentQuota, {
          agents: agents.map(({ key, model }) => ({
            id: key,
            name: names[key] ?? (model.externalRoute ? model.providerName : model.modelName) ?? model.model,
            icon: Logo(key) ?? h(IconAgentPresetOutlineRegular, { size: 16 }),
          })),
          headerAction: h('div', { className: 'actions' },
            agents.length > 0 && h('div', { className: 'field' },
              h('span', { className: 'field-label' }, text('工作区', 'Workspace')),
              h(WorkspaceSelect, { workspaces, value: workspace?.id ?? '', disabled, onChange: setTarget })),
            h(Button, { variant: 'outline', size: 'sm', disabled, icon: h(IconRefreshOutlineRegular, { size: 14 }),
              onClick: () => run(text('检测中…', 'Checking…'), async () => {
                await host.refresh()
                setStatus(text('刷新于 ', 'Refreshed at ') + new Date().toLocaleTimeString())
              }) }, text('重新检测', 'Refresh'))),
          renderControls: id => {
            const entry = agents.find(row => row.key === id)
            const agent = entry.model
            const matchingIds = new Set(externalModels.filter(m => group(m) === id).map(m => m.id))
            const recent = chats.filter(chat => matchingIds.has(chat.model) && chat.workspace === workspace?.path && !chat.archived)
              .sort((a, b) => b.updated - a.updated)[0]
            return h(React.Fragment, null,
              h('div', { className: 'cli-row' },
                h('div', { className: 'cli-status' }, h(StateDot, { state: 'done' }),
                  h('span', { className: 'meta' }, agent.providerName + ' · ' + agent.modelName)),
                h('div', { className: 'actions' },
                  recent && h(Button, { variant: 'outline', size: 'sm', disabled, onClick: () => open(recent.id) },
                    text('继续最近会话', 'Continue latest')),
                  h(Button, { variant: 'primary', size: 'sm', disabled: disabled || !workspace, onClick: () => create(agent) },
                    text('新建会话', 'New chat')))),
              renderSlot && renderSlot('heron.agent-tools.agent-settings', {}, { only: id }))
          },
        }),
        renderSlot && renderSlot('heron.agent-tools.section', {}),
        h('p', null, agents.length ? text(
          '发送消息时连接外部 Agent。仅支持文本，工具权限由宿主和外部 Agent 管理。',
          'External agents connect when you send a message. Text only. The host and agent manage tool permissions.',
        ) : text(
          '当前宿主未注册外部 Agent。在宿主配置的 externalAgents 中添加 ACP、Codex 或 AG-UI，重启宿主后生效。',
          'No external agents are registered. Add ACP, Codex or AG-UI to externalAgents in the host configuration, then restart the host.',
        )),
        (error || busy || status) && h('p', { role: error ? 'alert' : 'status' }, error || busy || status))
    }
    function apply(ctx) {
      const { managedHost: host, sessions, uiWorkspace } = ctx
      if (host.info.gatewayOnly) return
      const text = (zh, en) => ctx.locale.getSnapshot().active.startsWith('zh') ? zh : en
      const nav = { id: 'agent-tools', order: 25, label: () => text('Agent 工具', 'Agent tools') }
      ctx.slots.inject('settings.section.icon', () => ctx.slots.register({
        name: 'settings.section.icon', ...nav,
      }, ({ size }) => h(IconAgentPresetOutlineRegular, { size })))
      ctx.slots.inject('settings.section', () => ctx.slots.register({
        name: 'settings.section', ...nav,
        inject: () => ({ host, sessions, uiWorkspace, text }),
        children: {
          'heron.agent-tools.agent-settings': { kind: 'list', scope: 'root' },
          'heron.agent-tools.section': { kind: 'list', scope: 'root' },
        },
      }, AgentTools))
    }
    return { inject: ['slots', 'sessions', 'uiWorkspace', 'managedHost', 'locale'], apply }
  },
})
