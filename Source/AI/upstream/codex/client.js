window.__ModuleLoader__.load({
  id: '@common/codex',
  factory: require => {
    const React = require('react'), h = React.createElement
    const { Button, StateDot, IconRefreshOutlineRegular } = require('@deepseek-ai/dsh-client-ui-primitives')
    const css = `
.heron-codex-settings{display:flex;flex-direction:column;gap:10px;padding-top:12px;border-top:.5px solid var(--dsw-alias-border-l2);font-size:13px;line-height:20px;color:var(--dsw-alias-label-primary)}
.heron-codex-settings *{box-sizing:border-box}
.heron-codex-row{display:flex;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:8px 12px}
.heron-codex-copy{display:flex;flex-direction:column;gap:2px;min-width:0}
.heron-codex-title-line{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
.heron-codex-title{margin:0;font-size:13px;line-height:20px;font-weight:500;color:var(--dsw-alias-label-primary)}
.heron-codex-settings p{margin:0;font-size:12px;line-height:18px;color:var(--dsw-alias-label-tertiary);overflow-wrap:anywhere}
.heron-codex-settings .actions{display:flex;align-items:center;flex-wrap:wrap;gap:8px}
.heron-codex-settings .badge{display:inline-flex;align-items:center;gap:6px;color:var(--dsw-alias-label-secondary);font-size:12px;line-height:18px}
.heron-codex-settings .metric{display:flex;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:8px 12px;padding-top:10px;border-top:.5px solid var(--dsw-alias-border-l2)}
.heron-codex-settings a{color:var(--dsw-alias-label-link,var(--dsw-alias-label-primary));font-size:12px;text-underline-offset:3px}
.heron-codex-settings [role="alert"]{color:var(--dsw-alias-state-error-primary)}
`
    async function request(action, fields) {
      const response = await fetch(new URL('heron-ai-codex', document.baseURI), { credentials: 'same-origin',
        ...(action ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ action, ...fields }) } : {}) })
      const value = await response.json()
      if (!response.ok) throw Error(value.error ?? 'Codex 操作失败')
      return value
    }
    function Settings() {
      const [state, setState] = React.useState(null), [busy, setBusy] = React.useState(false), [error, setError] = React.useState(''), [message, setMessage] = React.useState('')
      const refresh = async () => { const value = await request(); setState(value); setError('') }
      React.useEffect(() => {
        let disposed = false
        const update = () => request().then(value => { if (!disposed) { setState(value); setError('') } }).catch(failure => { if (!disposed) setError(failure.message) })
        void update()
        return () => { disposed = true }
      }, [])
      React.useEffect(() => {
        if (!state?.login) return
        let disposed = false
        const timer = setInterval(() => { void request().then(value => { if (!disposed) { setState(value); setError('') } }).catch(failure => { if (!disposed) setError(failure.message) }) }, 5000)
        return () => { disposed = true; clearInterval(timer) }
      }, [state?.login?.loginId])
      const run = async (action, fields) => {
        setBusy(true); setError(''); setMessage('')
        try {
          if (action === 'status') { await refresh(); return }
          const value = await request(action, fields)
          if (action === 'refresh') setMessage('已刷新 ' + value.result.count + ' 个模型')
          await refresh()
        } catch (failure) { setError(failure.message) }
        finally { setBusy(false) }
      }
      const button = (label, action, fields, variant = 'outline') => h(Button, { variant, size: 'sm', disabled: busy,
        ...(action === 'refresh' || action === 'status' ? { icon: h(IconRefreshOutlineRegular, { size: 14 }) } : {}),
        onClick: () => run(action, fields) }, label)
      const account = state?.account, connected = account?.type === 'chatgpt'
      return h('div', { className: 'heron-codex-settings', 'aria-busy': busy }, h('style', null, css),
        h('div', { className: 'heron-codex-row' },
          h('div', { className: 'heron-codex-copy' },
            h('div', { className: 'heron-codex-title-line' },
              h('span', { className: 'heron-codex-title' }, 'ChatGPT 账号'),
              h('span', { className: 'badge' }, h(StateDot, { state: !state && !error ? 'ongoing' : connected ? 'done' : 'warning' }),
                !state ? error ? '检测失败' : '检测中' : connected ? '已登录' : '未登录')),
            h('p', null, connected ? account.email || 'ChatGPT 订阅账号' : '使用 ChatGPT 订阅登录 Codex。')),
          h('div', { className: 'actions' },
            connected ? button('退出账号', 'logout') : button('登录 ChatGPT', 'login', undefined, 'primary'),
            button('刷新账号', 'status'))),
        state?.login?.authUrl && h('div', { className: 'actions' },
          h('a', { href: state.login.authUrl, target: '_blank', rel: 'noreferrer' }, '打开 ChatGPT 登录页面'), button('取消登录', 'cancelLogin')),
        h('div', { className: 'metric' },
          h('span', { className: 'heron-codex-title' }, '模型目录'),
          button('刷新模型目录', 'refresh')),
        (error || state?.loginFailure) && h('p', { role: 'alert' }, error || state.loginFailure),
        message && h('p', { role: 'status' }, message))
    }
    function apply(ctx) {
      ctx.slots.inject('heron.agent-tools.agent-settings', () => ctx.slots.register({
        name: 'heron.agent-tools.agent-settings', id: 'codex', order: 10,
      }, Settings))
    }
    return { inject: ['slots'], apply }
  },
})
