window.__ModuleLoader__.load({
  id: '@heron-ai/dsh-heron-ai',
  factory: require => {
    const React = require('react')
    const Ui = require('@deepseek-ai/dsh-client-ui-primitives')
    const h = React.createElement
    const phoneMedia = matchMedia('(max-width: 767px)')
    /* HERON_AI_WORKSPACES */
    /* HERON_AI_THEMES */
    let widgets
    function Widget({ kind, values }) {
      const root = React.useRef(null), mounted = React.useRef(null), latest = React.useRef(values)
      latest.current = values
      const [error, setError] = React.useState('')
      React.useEffect(() => {
        let disposed = false
        const devServer = window.__HERON_AI_UI_DEV_SERVER__
        if (!devServer && !document.querySelector('link[data-heron-ai-widgets]')) {
          const css = document.createElement('link'); css.rel = 'stylesheet'; css.href = new URL('heron-ai-acp/ui/widgets.css', document.baseURI).href; css.dataset.heronAIWidgets = 'true'; document.head.appendChild(css)
        }
        ;(widgets ??= (devServer
          ? import(devServer + '/@vite/client').then(() => import(devServer + '/src/dsh-widgets.ts'))
          : import(new URL('heron-ai-acp/ui/widgets.js', document.baseURI).href)).catch(error => { widgets = null; throw error })).then(module => {
          if (!disposed) mounted.current = module.mountWidget(root.current, kind, latest.current)
        }).catch(error => { if (!disposed) setError(error.message) })
        return () => { disposed = true; mounted.current?.dispose(); mounted.current = null }
      }, [kind])
      React.useEffect(() => { mounted.current?.update(values) })
      return h('span', { ref: root, className: 'heron-ai-dsh-widget' }, error || null)
    }
    const dismissedCredentials = new Set()
    let credentialOnboardingOffered = false
    function PublicAICard({ providers }) {
      const offer = credentialPolicy.publicOffer
      const provider = offer && providers.find(provider => provider.provider === offer.provider)
      if (!provider) return null
      return h('article', { className: 'heron-ai-public-card' },
        h('header', { className: 'heron-ai-public-card-title' },
          brandAssets[offer.provider] ? h('img', { src: brandAssets[offer.provider], alt: '', 'aria-hidden': true }) : null,
          h('strong', null, provider.displayName)),
        h('p', { className: 'heron-ai-public-card-offer' }, offer.text))
    }
    // Filled at composition: notices for retired channels, shown in the public card's style.
    const providerNotices = /* HERON_AI_PROVIDER_NOTICES */ []
    function ProviderNoticeCard({ notice }) {
      return h('article', { className: 'heron-ai-public-card', 'data-tone': 'notice' },
        h('header', { className: 'heron-ai-public-card-title' },
          brandAssets[notice.id] ? h('img', { src: brandAssets[notice.id], alt: '', 'aria-hidden': true }) : null,
          h('strong', null, notice.name)),
        h('p', { className: 'heron-ai-public-card-offer' }, notice.text))
    }
    function ModelsHeaderCards({ providers }) {
      const cards = [h(PublicAICard, { key: 'public', providers }),
        ...providerNotices.map(notice => h(ProviderNoticeCard, { key: notice.id, notice })),
        ...(globalThis.__HERON_AI_DSH_PROVIDERS__ ?? []).flatMap(provider => {
          const signIn = providerSignIn[provider.id]
          return signIn?.disabled && signIn.modelAccess
            ? [h(ManualKeyCard, { key: provider.id, provider, signIn })] : []
        })]
      return cards.length > 1 ? h('div', { className: 'heron-ai-models-header-cards' }, cards) : cards[0]
    }
    // Filled at composition: providers whose card offers an account sign-in. The route answers
    // GET with { phase: idle | pending | signedIn | failed, url?, user?, message? } and POST by starting a login.
    const providerSignIn = /* HERON_AI_PROVIDER_SIGN_IN */ {}
    function ManualKeyCard({ provider, signIn }) {
      const [row, setRow] = React.useState(null), [editing, setEditing] = React.useState(false), [error, setError] = React.useState('')
      React.useEffect(() => {
        let cancelled = false
        api('/heron-ai-acp/credentials?provider=' + encodeURIComponent(provider.id)).then(
          value => { if (!cancelled) setRow(value) },
          failure => { if (!cancelled) setError(failure.message) })
        return () => { cancelled = true }
      }, [provider.id])
      return h('article', { className: 'heron-ai-public-card heron-ai-manual-key-card' },
        h('header', { className: 'heron-ai-public-card-title' },
          brandAssets[provider.id] ? h('img', { src: brandAssets[provider.id], alt: '', 'aria-hidden': true }) : null,
          h('strong', null, provider.name)),
        h('div', { className: 'heron-ai-provider-sign-in' },
          h('button', { type: 'button', className: 'heron-ai-provider-sign-in-button', disabled: !row?.credential,
            onClick: () => setEditing(true) }, row?.credential_configured ? '更新 API Key' : '配置 API Key'),
          h('button', { type: 'button', className: 'heron-ai-provider-sign-in-button', disabled: true, title: '请使用 API Key' }, signIn.label)),
        error ? h('span', { className: 'heron-ai-provider-sign-in-status', role: 'alert' }, error) : null,
        editing ? h(Widget, { kind: 'providers', values: {
          dialogOnly: true, requestedProvider: provider.id, busy: false, error: '',
          providers: [{ ...row, credential: { ...row.credential, label: provider.name + ' API Key' } }],
          dismiss: () => setEditing(false),
          saveToken: async (id, token) => {
            await api('/heron-ai-acp/settings', { provider: id, token }, 'PUT')
            setRow({ ...row, credential_configured: true })
            document.dispatchEvent(new CustomEvent('heron-ai-credential-saved', { detail: { provider: id } }))
          },
        } }) : null)
    }
    function useProviderSignIn(provider, signIn, onComplete) {
      const [status, setStatus] = React.useState(null), [error, setError] = React.useState('')
      const [busy, setBusy] = React.useState(false)
      const pending = status?.phase === 'pending'
      const revision = React.useRef(0)
      React.useEffect(() => {
        if (!signIn || busy || (!pending && (onComplete || status))) return
        const current = ++revision.current
        let timer
        const read = async () => {
          try {
            const next = await api(signIn.path)
            if (current !== revision.current) return
            setError('')
            if (next.phase === 'signedIn' && pending) {
              document.dispatchEvent(new CustomEvent('heron-ai-credential-saved', { detail: { provider } }))
              try { await onComplete?.() }
              catch (failure) { setError(failure.message) }
            }
            setStatus(next)
          } catch (failure) { if (current === revision.current) setError(failure.message) }
          if (pending && current === revision.current) timer = setTimeout(read, 2000)
        }
        if (pending) timer = setTimeout(read, 2000)
        else void read()
        return () => { revision.current++; clearTimeout(timer) }
      }, [signIn, provider, pending, busy])
      const change = async (method, suffix = '') => {
        revision.current++
        setBusy(true); setError('')
        try {
          const next = await api(signIn.path + suffix, {}, method)
          setStatus(next)
          if (method === 'POST' && next.url) window.open(next.url, '_blank', 'noopener,noreferrer')
        } catch (failure) { setError(failure.message) }
        finally { setBusy(false) }
      }
      return { status, pending, busy, error: error || (status?.phase === 'failed' ? status.message : ''),
        start: () => change('POST'), clear: () => change('DELETE'),
        cancel: () => pending && change('DELETE', '?pending=1') }
    }
    function ProviderSignIn({ provider, signIn }) {
      const { status, pending, busy, error, start, clear } = useProviderSignIn(provider, signIn)
      const signedIn = status?.phase === 'signedIn'
      return h('span', { className: 'heron-ai-provider-sign-in' },
        h('button', { type: 'button', className: 'heron-ai-provider-sign-in-button', disabled: busy || pending, onClick: start },
          signedIn ? '重新登录' : signIn.label),
        signIn.clearLabel ? h('button', { type: 'button', className: 'heron-ai-provider-sign-in-button',
          disabled: busy || !(signedIn || pending || status?.canClear), onClick: clear }, signIn.clearLabel) : null,
        signedIn ? h('span', { className: 'heron-ai-provider-sign-in-status' }, '已登录' + (status.user ? '：' + status.user : '')) : null,
        pending ? h('span', { className: 'heron-ai-provider-sign-in-status' }, '请在浏览器中完成登录，',
          h('a', { href: status.url, target: '_blank', rel: 'noopener noreferrer',
            onClick: event => { event.preventDefault(); window.open(status.url, '_blank', 'noopener,noreferrer') } }, '未打开浏览器？点此登录')) : null,
        error ? h('span', { className: 'heron-ai-provider-sign-in-status', role: 'alert' }, error) : null)
    }
    function CredentialDialog({ request, dismiss, selectPersonalModel }) {
      const { provider, row, quotaExhausted } = request
      const option = providerSignIn[provider]
      const signIn = option?.path && !option.disabled ? option : null
      const finish = async () => {
        if (quotaExhausted) await selectPersonalModel(provider, request.model)
      }
      const login = useProviderSignIn(provider, signIn, async () => { await finish(); dismiss() })
      return h(Widget, { kind: 'providers', values: { dialogOnly: true, providers: [row], busy: false, error: '',
        requestedProvider: provider, requestError: signIn && !quotaExhausted && !row.credentialIssue ? '' : request.message,
        signIn: signIn ? { label: signIn.label, busy: login.busy, pending: login.pending, url: login.status?.url,
          error: login.error, start: login.start, cancel: login.cancel } : undefined,
        saveLabel: quotaExhausted ? '保存并切换' : undefined, dismiss,
        saveToken: async (id, token) => {
          await api('/heron-ai-acp/settings', { provider: id, token }, 'PUT')
          await finish()
          document.dispatchEvent(new CustomEvent('heron-ai-credential-saved', { detail: { provider: id } }))
        },
      } })
    }
    function CredentialPrompt({ provider, sessionId, selectPersonalModel }) {
      const [request, setRequest] = React.useState(null)
      const requested = React.useRef(null)
      const previous = React.useRef({ provider, sessionId })
      React.useEffect(() => {
        let disposed = false, pending = false
        const switched = previous.current.sessionId === sessionId && previous.current.provider
          && provider && previous.current.provider !== provider
        previous.current = { provider, sessionId }
        if (switched) dismissedCredentials.delete(provider + ':missing')
        requested.current = null; setRequest(null)
        if (!provider) return
        let timer
        const check = async () => {
          if (pending || requested.current) return
          pending = true
          try {
            if (provider === 'heronAI') {
              const fallback = credentialPolicy.quotaFallback
              if (!fallback) { clearInterval(timer); return }
              const quota = await api('/heron-ai-acp/public')
              if (!quota.configured || quota.unlimited || !(quota.quota_issue
                  || Number.isFinite(quota.limit_tokens) && quota.used_tokens >= quota.limit_tokens)) return
              const key = `heron-ai:quota:${sessionId}:${quota.quota_issue?.revision ?? quota.limit_tokens}`
              if (dismissedCredentials.has(key)) return
              // Existing personal credentials remain the user's model-menu choice.
              if ((await api('/heron-ai-acp/providers')).anyCredentialConfigured) return
              const row = await api('/heron-ai-acp/credentials?provider=' + encodeURIComponent(fallback.provider))
              if (!disposed) {
                const value = { row, key, provider: fallback.provider, model: quota.model, quotaExhausted: true,
                  message: (quota.quota_issue?.message ?? fallback.exhaustedMessage ?? '免费额度已用完，请配置个人 Token。')
                    + ' ' + fallback.message }
                requested.current = value; setRequest(value)
              }
              return
            }
            const catalog = await api('/heron-ai-acp/providers')
            const noneConfigured = !catalog.anyCredentialConfigured
            if (!noneConfigured) credentialOnboardingOffered = true
            const firstRun = noneConfigured && !credentialOnboardingOffered
            const target = firstRun && !switched && credentialPolicy.firstRun ? credentialPolicy.firstRun
              : ['deepseek-official', ...credentialPolicy.prompted ?? []].includes(provider) ? provider : null
            if (!target) {
              // Configured non-prompted providers (e.g. Cursor/Codex/AGY) never need repeated polling.
              if (!noneConfigured) clearInterval(timer)
              return
            }
            const row = await api('/heron-ai-acp/credentials?provider=' + encodeURIComponent(target))
            const key = !row.credential_configured ? (firstRun || switched ? target + ':missing' : null)
              : row.credentialIssue ? target + ':' + row.credentialIssue.revision : null
            if (!disposed && key && !dismissedCredentials.has(key)) {
              credentialOnboardingOffered = true
              const value = { row, key, provider: target, message: !row.credential_configured ? '请先配置 Token。' : row.credentialIssue.message }
              requested.current = value; setRequest(value)
            }
          } catch {} finally { pending = false }
        }
        void check()
        timer = setInterval(check, 15000)
        return () => { disposed = true; clearInterval(timer) }
      }, [provider, sessionId])
      if (!request) return null
      return h(CredentialDialog, { key: request.key, request, selectPersonalModel,
        dismiss: () => { dismissedCredentials.add(request.key); requested.current = null; setRequest(null) },
      })
    }
    // Filled at composition: business packages name the channel tokens the chat asks for and where an
    // exhausted public quota switches to; colored marks render as images instead of single-color masks.
    const credentialPolicy = /* HERON_AI_CREDENTIAL_POLICY */ {}
    const coloredBrands = /* HERON_AI_COLORED_BRANDS */ []
    const brandAssets = /* HERON_AI_BRAND_ASSETS */ {}
    const brandScales = /* HERON_AI_BRAND_SCALES */ {}
    const inject = ['slots', 'uiConversation', 'uiWorkspace', 'sessions', 'workspaces', 'remote', 'remote.session', 'remote.settings']
    const css = `
      [data-row-key^="session:"]:has([data-heron-ai-session-provider]){font-family:var(--ds-font-family-code)}
      .heron-ai-public-card{display:flex;flex-direction:column;gap:12px;padding:12px 14px;border:.5px solid var(--dsw-alias-settings-card-stroke);border-radius:var(--dsw-radius-xl);background:var(--dsw-alias-settings-card-fill)}
      .heron-ai-public-card-title{display:flex;align-items:center;gap:6px;min-height:28px;font-size:14px;line-height:22px;color:var(--dsw-alias-label-primary)}
      .heron-ai-public-card-title img{width:16px;height:16px;object-fit:contain}
      .heron-ai-public-card-title strong{font-weight:500}
      .heron-ai-public-card-offer{margin:0;color:var(--dsw-alias-state-business-primary);font-size:14px;font-weight:600;line-height:22px}
      .heron-ai-models-header-cards{display:flex;flex-direction:column;gap:12px}
      /* Keep the native editor in its row. Share the section's flex order across the header and provider list. */
      :has(> [data-slot="settings.models.header"]):has(> ul > li [data-heron-ai-primary-login]) {
        reading-flow: flex-visual;
        .heron-ai-models-header-cards, > ul { display: contents; }
        .heron-ai-manual-key-card { order: 1; }
        > ul > li:not(:has([data-heron-ai-primary-login])), > ul ~ * { order: 2; }
      }
      .heron-ai-public-card[data-tone=notice] .heron-ai-public-card-offer{color:var(--dsw-alias-label-secondary)}
      .heron-ai-provider-card-extras{display:flex;flex-direction:column;align-items:flex-start;gap:8px}
      .heron-ai-provider-sign-in{display:flex;align-items:center;flex-wrap:wrap;gap:8px;font-size:13px;line-height:20px;color:var(--dsw-alias-label-secondary)}
      .heron-ai-provider-sign-in-button{height:28px;padding:0 10px;border:.5px solid var(--dsw-alias-border-l3);border-radius:8px;background:transparent;color:var(--dsw-alias-label-primary);font:inherit;cursor:pointer}
      .heron-ai-provider-sign-in-button:not(:disabled):hover{background:var(--dsw-alias-interactive-bg-hover)}
      .heron-ai-provider-sign-in-button:disabled{color:var(--dsw-alias-label-dimmed);cursor:default}
      .heron-ai-provider-sign-in-status a{color:var(--dsw-alias-button-primary-fill)}
      .heron-ai-model-provider-setup{display:block;width:100%;min-height:30px;padding:5px 7px 5px 29px;border:0;border-radius:var(--dsw-radius-sm);background:transparent;color:var(--dsw-alias-label-secondary);font:inherit;font-size:12px;text-align:left;cursor:pointer}
      .heron-ai-model-provider-setup:hover{background:var(--dsw-alias-interactive-bg-hover);color:var(--dsw-alias-label-primary)}
      .heron-ai-model-brand{display:inline-block;width:16px;height:16px;flex:none;object-fit:contain}
      .heron-ai-model-group{display:none}
      [data-menu-group]:has(>[data-menu-group-heading] .heron-ai-model-group)+[data-menu-group]{margin-top:4px;padding-top:4px;border-top:.5px solid var(--dsw-alias-border-l2)}
      [data-menu-group]:has(>[data-menu-group-heading] .heron-ai-model-group)>[data-menu-group-heading]{padding-top:8px;padding-bottom:4px;font-size:12px;font-weight:600;color:var(--dsw-alias-label-tertiary)}
      .heron-ai-model-credits{flex:none;color:var(--dsw-alias-label-secondary);background:var(--dsw-alias-interactive-bg-hover);border-radius:4px;padding:1px 5px;font-size:11px}
      .heron-ai-model-access{flex:none;color:var(--dsw-alias-label-secondary);background:var(--dsw-alias-interactive-bg-hover);border-radius:4px;padding:1px 5px;font-size:11px}
      .heron-ai-model-provider-setup:focus-visible{outline:2px solid var(--dsw-focus-ring-color,var(--dsw-alias-border-l3));outline-offset:-2px}
      [data-heron-ai-acp-mcp=true]>section>div:first-of-type{display:none!important}
    `
    function installMobilePresentation(ctx) {
      const icon = path => h('svg', { width: 20, height: 20, viewBox: '0 0 24 24', fill: 'none', stroke: 'currentColor', strokeWidth: 1.7, 'aria-hidden': true },
        h('path', { d: path, strokeLinecap: 'round', strokeLinejoin: 'round' }))
      function Header({ renderSlot }) {
        return h('div', { className: 'heron-ai-mobile-header' },
          h('button', { className: 'heron-ai-mobile-icon', type: 'button', 'aria-label': '会话列表', onClick: () => ctx.layout.showSidebar() },
            icon('M4 6h16M4 12h16M4 18h16')),
          h('span', { className: 'heron-ai-mobile-title' }, 'AI 助手'),
          h('div', { className: 'heron-ai-mobile-header-actions' },
            h('button', { className: 'heron-ai-mobile-icon', type: 'button', 'aria-label': '设置', onClick: () => ctx.settingsShell.open('general') },
              icon('M4 7h16M4 17h16M8 4v6M16 14v6')),
            renderSlot('heronAI.mobile.header.action', {})))
      }
      function Controls({ commands, fileInput, permission, plan, left, right, model, activity, meter, submit, expanded }) {
        // TODO(HeronAIMobile 图片): 在“添加”菜单增加独立的“图片”入口，用独立的 image/*
        // 选择请求接入现有附件上传。必须与 Kuikly/Android 的 onShowFileChooser 协同，
        // 真机验证系统图片选择器、单/多选、取消、URI 回传和上传预览后再启用；
        // 当前只保留“文件”入口，不能把普通文件选择器当作图片功能交付。
        return h('div', { className: 'heron-ai-mobile-controls' }, fileInput,
          !expanded && commands,
          !expanded && h('div', { className: 'heron-ai-mobile-permission' }, permission),
          !expanded && h('div', { className: 'heron-ai-mobile-extras' }, plan, left, right, meter),
          !expanded && h('div', { className: 'heron-ai-mobile-model' }, model),
          h('div', { className: 'heron-ai-mobile-submit', 'data-expanded': expanded || undefined }, activity, submit))
      }
      const ModelLabel = ({ model }) => model.name.replace(/^[^/]+\/\s*/, '').trim()
      for (const [name, component] of [['conversation.header.leading', Header], ['conversation.input.controls', Controls],
        ['conversation.input.model.label', ModelLabel]]) {
        ctx.slots.inject(name, () => {
          let release
          const update = () => {
            const enabled = phoneMedia.matches && !window.__HERON_AI_SESSION_VIEW__
            if (enabled && !release) release = ctx.slots.register({ name, id: 'heron-ai-mobile-presentation', priority: -200,
              ...(name === 'conversation.header.leading' ? { children: { 'heronAI.mobile.header.action': { kind: 'list', scope: 'root' } } } : {}) }, component)
            else if (!enabled && release) { release(); release = undefined }
          }
          update(); phoneMedia.addEventListener('change', update)
          return () => { phoneMedia.removeEventListener('change', update); release?.() }
        })
      }
    }
    async function api(path, body, method = 'POST') {
      const response = await fetch(new URL(path.replace(/^\/+/, ''), document.baseURI), { credentials: 'same-origin', ...(body ? {
        method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
      } : {}) })
      const text = await response.text()
      let value
      try { value = text ? JSON.parse(text) : {} }
      catch { throw new Error('设置服务暂时不可用，请刷新页面后重试') }
      if (!response.ok) throw new Error(value.error ?? 'ACP request failed')
      if (!text) throw new Error('设置服务返回为空，请刷新页面后重试')
      return value
    }
    function apply(ctx) {
      installWorkspaceProjects(ctx, React)
      installHeronAIThemes(ctx, React)
      function SessionBrand({ sessionId, size = 16 }) {
        const list = React.useSyncExternalStore(listener => ctx.sessions.list.subscribe(listener), () => ctx.sessions.list.getSnapshot())
        const row = list.byId[sessionId]
        const selected = list.projectionsBySession?.[sessionId]?.values?.modelSelection ?? row?.projectionValues?.modelSelection
        const route = row?.running ? selected?.lastUsed ?? selected?.next : selected?.next ?? selected?.lastUsed
        const provider = route?.provider
        const agent = provider === 'codex-native' ? 'codex' : provider?.startsWith('acp-') ? provider.slice(4).replace(/-acp$/, '') : provider
        const id = agent === 'deepseek-official' || agent === 'deepseek-account' ? 'deepseek' : agent
        const source = brandAssets[id]
        const label = ({ codex: 'Codex', cursor: 'Cursor', antigravity: 'Antigravity', claude: 'Claude' })[id] ?? provider
        const title = route ? `${label} · ${route.model}` : undefined
        const style = { display: 'inline-flex', width: size, height: size, flex: 'none', alignItems: 'center', justifyContent: 'center' }
        return h('span', { 'data-heron-ai-session-provider': provider ?? '', title, 'aria-label': title, style },
          !source ? provider ? h('span', { style: { fontSize: size * .65, fontWeight: 600 } }, agent.slice(0, 2).toUpperCase())
            : h(Ui.IconNewChatOutlineRegular, { size }) : coloredBrands.includes(id)
            ? h('img', { src: source, alt: '', style: { width: '100%', height: '100%', objectFit: 'contain' } })
            : h('span', { 'aria-hidden': true, style: { width: '100%', height: '100%', display: 'block',
              background: id === 'antigravity' ? 'linear-gradient(155deg, #4385ff 10%, #9881ef 42%, #f1919b 64%, #f2bd7a 82%)' : 'currentColor',
              maskImage: `url("${source}")`, WebkitMaskImage: `url("${source}")`, maskSize: 'contain', maskRepeat: 'no-repeat', maskPosition: 'center' } }))
      }
      for (const name of ['sidebar.session.row.icon', 'better-sidebar.session.icon'])
        ctx.slots.inject(name, () => ctx.slots.register({ name, id: 'heron-ai-session-brand' }, SessionBrand))
      ctx.provide('heronAIWidgets', { Widget, api })
      const managed = Object.entries(providerSignIn).filter(([, signIn]) => signIn.modelAccess)
      if (managed.length) {
        const accessByProvider = new Map(managed)
        ctx.on('model/catalog-view', async (_catalog, next) => {
          const catalog = await next()
          const groups = await Promise.all(catalog.groups.map(async group => {
            const signIn = accessByProvider.get(group.id)
            if (!signIn || !group.models.length) return group
            const status = await api(signIn.modelAccess).catch(() => null)
            if (status?.phase === 'gateway') return group
            const permissions = status?.phase === 'ready' && Array.isArray(status.modelIds) ? new Set(status.modelIds) : null
            let badge = '权限待确认', reason = '暂时无法核对模型权限，请稍后重试'
            if (permissions) {
              badge = '无权限'; reason = '你没有这个模型权限，请自行向上级申请'
            } else if (status?.phase === 'missing') {
              badge = '待配置'; reason = '请在设置 → 模型配置 API Key'
            } else if (status?.phase === 'invalid') {
              badge = 'Key 无效'; reason = '请在设置 → 模型重新配置 API Key'
            }
            return { ...group, models: group.models.map(model => permissions?.has(model.id) ? model : {
              ...model, metadata: { ...model.metadata, accessBadge: badge, disabledReason: reason },
            }) }
          }))
          return { ...catalog, groups }
        })
        ctx.inject(['modelDirectories'], scope => scope.effect(() => {
          const refresh = () => scope.modelDirectories.refreshCatalog()
          const credentialSaved = event => { if (accessByProvider.has(event.detail?.provider)) refresh() }
          document.addEventListener('heron-ai-credential-saved', credentialSaved)
          const timer = setInterval(refresh, 30000)
          refresh()
          return () => { clearInterval(timer); document.removeEventListener('heron-ai-credential-saved', credentialSaved) }
        }))
      }
      const sharedProvider = provider => globalThis.__HERON_AI_DSH_PROVIDERS__?.some(item => item.id === provider.id && item.public)
      ctx.inject(['settingsShell'], scope => {
        scope.slots.inject('conversation.input.model.provider-setup', () => scope.slots.register({
          name: 'conversation.input.model.provider-setup', id: 'heron-ai-provider-setup',
        }, ({ provider, close }) => h('button', {
          type: 'button', role: 'menuitem', className: 'heron-ai-model-provider-setup',
          'aria-label': sharedProvider(provider) ? '查看公共额度' : `配置 ${provider.name} ${providerSignIn[provider.id]?.modelAccess ? 'API Key' : 'Token'}`,
          onKeyDown: event => { if (event.key !== 'Escape') event.stopPropagation() },
          onClick: () => { close(); scope.settingsShell.open('models') },
        }, sharedProvider(provider) ? '公共额度' : providerSignIn[provider.id]?.modelAccess ? '配置 API Key' : '配置 Token')))
      })
      // Model menu: brand marks, credit multipliers and the provider-qualified caption.
      // Provider headings are text only, so brand marks identify model rows alone; the hidden marker
      // only scopes the heading and separator styles to this menu.
      const normalizeBrand = id => id === 'deepseek-official' || id === 'deepseek-account' ? 'deepseek' : id
      const ModelBrand = ({ provider, model, placement }) => {
        if (placement === 'group') return h('span', { className: 'heron-ai-model-group', 'aria-hidden': true })
        const brand = normalizeBrand(model?.metadata?.brand)
        const id = brandAssets[brand] ? brand : normalizeBrand(provider?.id)
        const source = id === undefined ? undefined : brandAssets[id]
        const shared = { className: 'heron-ai-model-brand', 'data-placement': placement, 'aria-hidden': true }
        if (!source) return h(Ui.IconDataOutlineRegular, { ...shared, size: 16 })
        const transform = `scale(${brandScales[id] ?? 0.8})`
        return coloredBrands.includes(id)
          ? h('img', { ...shared, style: { transform }, src: source, alt: '' })
          : h('span', { ...shared, style: { transform, background: 'currentColor',
            maskImage: `url("${source}")`, WebkitMaskImage: `url("${source}")`, maskSize: 'contain', maskRepeat: 'no-repeat', maskPosition: 'center' } })
      }
      ctx.slots.inject('conversation.input.model.icon', () => ctx.slots.register({
        name: 'conversation.input.model.icon', id: 'heron-ai-model-brand',
      }, ModelBrand))
      ctx.slots.inject('conversation.input.model.badge', () => ctx.slots.register({
        name: 'conversation.input.model.badge', id: 'heron-ai-model-credits',
      }, ({ model }) => typeof model.metadata?.accessBadge === 'string'
        ? h('span', { className: 'heron-ai-model-access', title: model.metadata.disabledReason }, model.metadata.accessBadge)
        : typeof model.metadata?.credits !== 'number' ? null : h('span', { className: 'heron-ai-model-credits' }, `x${model.metadata.credits.toFixed(2)}`)))
      ctx.slots.inject('conversation.input.model.label', () => ctx.slots.register({
        name: 'conversation.input.model.label', id: 'heron-ai-model-provider-label',
      }, ({ provider, model, placement }) => placement === 'option' ? model.name : `${provider.name} / ${model.name}`))
      ctx.slots.inject('settings.models.credential-prompt', () => ctx.slots.register({
        name: 'settings.models.credential-prompt', id: 'heron-ai-native-token',
      }, ({ provider, displayName, save, close }) => h(Widget, { kind: 'providers', values: {
        dialogOnly: true, busy: false, error: '', requestedProvider: provider,
        providers: [{ id: provider, credential: { label: `${displayName || 'DeepSeek'} Token`,
          placeholder: 'sk-…', help_url: 'https://platform.deepseek.com/api_keys', help_label: 'DeepSeek API Keys' } }],
        requestError: '请先配置 Token。', dismiss: close, saveToken: (_provider, token) => save(token),
      } })))
      // The host opens external links from its WebView2 NewWindowRequested handler.
      // An anchor's own target=_blank navigation is not always delivered there (it
      // varies with the WebView2 runtime), so route clicks through window.open(),
      // which reliably reaches the handler from a user gesture.
      // Filled at composition from the bundled provider catalog's credential help links.
      const credentialHelp = /* HERON_AI_CREDENTIAL_HELP */ {}
      ctx.slots.inject('settings.models.header', () => ctx.slots.register({
        name: 'settings.models.header', id: 'heron-ai-public-card',
      }, ModelsHeaderCards))
      for (const key of ['heron-ai-llm-pi-ai', 'llm-deepseek'])
        ctx.slots.inject('settings.models.provider-card', () => ctx.slots.register({ name: 'settings.models.provider-card', key },
          ({ provider }) => {
            const help = credentialHelp[provider.provider], signIn = providerSignIn[provider.provider]
            const line = help ? h('span', { style: { fontSize: 14, color: 'var(--dsw-alias-label-secondary)' } },
              '没有 Token？前往 ', h('a', { href: help.url, target: '_blank', rel: 'noopener noreferrer',
                onClick: event => { event.preventDefault(); window.open(help.url, '_blank', 'noopener,noreferrer') },
                style: { color: 'var(--dsw-alias-button-primary-fill)' } }, help.label), ' 获取。') : null
            return signIn && !signIn.disabled ? h('div', { className: 'heron-ai-provider-card-extras',
              'data-heron-ai-primary-login': provider.provider === credentialPolicy.firstRun ? '' : undefined },
              h(ProviderSignIn, { provider: provider.provider, signIn }), line) : line
          }))
      ctx.inject(['layout', 'settingsShell'], installMobilePresentation)
      ctx.effect(() => {
        const tag = document.createElement('style')
        tag.dataset.plugin = '@heron-ai/dsh-heron-ai'
        tag.dataset.pluginCss = '@heron-ai/dsh-heron-ai/controls.css'
        tag.textContent = css
        document.head.appendChild(tag)
        return () => tag.remove()
      })
      ctx.effect(() => {
        const typography = document.createElement('link')
        typography.rel = 'stylesheet'
        typography.href = new URL('heron-ai-acp/ui/typography/typography.css', document.baseURI).href
        document.head.appendChild(typography)
        return () => typography.remove()
      })
      // Retain the recent selection across DSH's per-process random ports, as in
      // FL's direct client. This changes navigation only, never sends a prompt.
      ctx.effect(() => {
        let saved = window.__HERON_AI_DSH_NAVIGATION__?.sessionId, pending = Promise.resolve()
        const persist = () => {
          const state = ctx.sessions.list.getSnapshot()
          if (state.phase !== 'ready') return
          const selected = ctx.uiWorkspace.selection.getSnapshot()
          const sessionId = selected.sessionId
          if (sessionId === saved) return
          saved = sessionId
          pending = pending.then(() => ctx.remote.settings.mutate('heron-ai-navigation', [sessionId
            ? { op: 'set', path: ['sessionId'], value: sessionId }
            : { op: 'unset', path: ['sessionId'] }], undefined)).catch(() => {})
        }
        const unsubscribe = ctx.uiWorkspace.selection.subscribe(persist)
        const stopList = ctx.sessions.list.subscribe(persist)
        return () => { unsubscribe(); stopList() }
      })
      let defaultProviderCache = null
      let defaultProviderPending = null
      ctx.on('connection/reset', () => {
        defaultProviderCache = null
        defaultProviderPending = null
      })
      const loadDefaultProvider = () => {
        if (defaultProviderCache) return Promise.resolve(defaultProviderCache)
        if (!defaultProviderPending) {
          defaultProviderPending = ctx.remote.session.modelCatalog().then(result => {
            if (result.ok && result.value?.default?.provider) {
              defaultProviderCache = result.value.default.provider
            }
            return defaultProviderCache
          }).catch(() => null).finally(() => { defaultProviderPending = null })
        }
        return defaultProviderPending
      }
      function SelectedModelCredential({ useProjection, sessionId }) {
        const projected = useProjection('modelSelection')
        const projectedProvider = projected?.next?.provider
        const [fallback, setFallback] = React.useState(defaultProviderCache)
        React.useEffect(() => {
          if (projectedProvider) return
          let disposed = false
          void loadDefaultProvider().then(next => {
            if (!disposed && next) setFallback(next)
          })
          return () => { disposed = true }
        }, [projectedProvider])
        const provider = projectedProvider ?? fallback
        return h(CredentialPrompt, { provider, sessionId, selectPersonalModel: async (target, model) => {
          const result = await ctx.remote.session.selectModel({ sessionId, provider: target, model })
          if (!result.ok) throw Error('Token 已保存，切换模型失败：' + result.error.message)
        } })
      }
      ctx.slots.inject('conversation.input.dock', () => ctx.slots.register({
        name: 'conversation.input.dock', id: 'heron-ai-model-credentials', order: 100,
      }, SelectedModelCredential))

    }
    return { inject, apply }
  },
})
