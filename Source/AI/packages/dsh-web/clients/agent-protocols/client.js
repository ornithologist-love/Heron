window.__ModuleLoader__.load({
  id: '@common/agent-protocols',
  factory: require => {
    const React = require('react'), h = React.createElement
    const { DisclosureRow, StateDot, TerminalBlock, CodeBlock, IconCodeOutlineRegular, IconEditOutlineRegular,
      IconCordisPluginOutlineRegular, IconLinkOutlineRegular } = require('@deepseek-ai/dsh-client-ui-primitives')
    const dots = { running: 'ongoing', waiting: 'warning', completed: 'done', failed: 'error', interrupted: 'warning' }
    const icons = { command: IconCodeOutlineRegular, file: IconEditOutlineRegular, mcp: IconCordisPluginOutlineRegular, tool: IconCordisPluginOutlineRegular, connection: IconLinkOutlineRegular }
    const labels = { commandLine: line => '命令第 ' + line + ' 行', signal: signal => '信号 ' + signal,
      exitCode: code => '退出码 ' + code, noExitCode: '退出状态未知', running: '执行中', failed: '失败', done: '已完成',
      copy: '复制输出', copied: '已复制', noOutput: '无输出', collapseAria: '收起输出', collapse: '收起',
      expandAria: count => '展开隐藏的 ' + count + ' 行', expand: count => '展开 ' + count + ' 行' }
    const css = `
.heron-external-activity{min-width:0;margin:6px 0;font-size:var(--dsh-content-font-size-secondary,13px)}
.heron-external-activity-title{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.heron-external-activity-state{display:inline-flex;align-items:center;gap:6px;margin-left:10px;color:var(--dsw-alias-label-tertiary);white-space:nowrap;font-size:12px}
.heron-external-activity[data-status="waiting"] .heron-external-activity-state{color:var(--dsw-alias-label-secondary)}
.heron-external-activity[data-status="failed"] .heron-external-activity-state{color:var(--dsw-alias-state-error-primary)}
.heron-external-activity-body{min-width:0;max-height:420px;overflow:auto;margin:6px 0 8px 22px}
.heron-external-activity-body pre{margin:0}
`
    const status = { running: '执行中', waiting: '等待批准', completed: '已完成', failed: '失败', interrupted: '已中断' }
    const kind = 'external-agent-activity'
    const definition = {
      kind, target: 'chat',
      match: { 'agent/activity': event => ({ id: JSON.stringify([event.data.turn, event.data.step, event.data.provider, event.data.activity.id]), role: 'start' }) },
      start: (_context, match) => match.event.data.activity,
      update: (context, match) => {
        const activity = match.event.data.activity
        return 'detailDelta' in activity ? { ...context.state, detail: ((context.state?.detail ?? '') + activity.detailDelta).slice(-64 * 1024) } : { ...context.state, ...activity }
      },
      buildViewNode: context => context.state && context.start ? {
        key: context.key, kind: context.kind, id: context.id, target: 'chat',
        anchorSeq: context.start.event.seq, location: context.start.location, data: context.state,
      } : null,
    }
    function Activity({ node, useDisclosure }) {
      const item = node.data, { expanded: open, toggle } = useDisclosure()
      const running = item.status === 'running'
      const expandable = item.kind === 'command' || Boolean(item.detail)
      const body = item.kind === 'command'
        ? h(TerminalBlock, { command: item.title, output: item.detail, running, runStateDot: false, labels })
        : item.detail && h(CodeBlock, { code: item.detail, lang: item.kind === 'file' ? 'diff' : item.kind === 'mcp' ? 'json' : 'text',
          diff: item.kind === 'file', streaming: running, copyLabel: '复制', copiedLabel: '已复制',
          toolbarLabels: { codeLabel: item.kind === 'file' ? '文件修改' : '输出', wrapLabel: '自动换行', unwrapLabel: '保持原始行宽' } })
      return h('div', { className: 'heron-external-activity', 'data-status': item.status },
        h(DisclosureRow, { icon: h(icons[item.kind] ?? IconCordisPluginOutlineRegular, { size: 16 }), title: item.title,
          titleClassName: 'heron-external-activity-title', open, expandable, onToggle: toggle,
          running, expandOnRowClick: true, keepContentWhenOpen: true,
          collapsedContent: h('span', { className: 'heron-external-activity-state', role: 'status' },
            h(StateDot, { state: dots[item.status] ?? 'ongoing' }), status[item.status] ?? item.status) },
        expandable && h('div', { className: 'heron-external-activity-body' }, body)))
    }
    function apply(ctx) {
      ctx.effect(() => {
        const style = document.createElement('style')
        style.textContent = css; document.head.append(style)
        return () => style.remove()
      })
      ctx.uiConversation.events.register(definition)
      ctx.slots.inject('conversation.chat.node', () => ctx.slots.register({ name: 'conversation.chat.node', key: kind }, Activity))
    }
    return { inject: ['uiConversation', 'slots'], apply }
  },
})
