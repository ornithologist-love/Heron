import './mobile.css'
import { useSyncExternalStore } from 'react'
import { IconAgentPresetOutlineRegular, IconDataOutlineRegular, IconNewChatOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import { ProviderIcon } from '../client-ui-settings-models/client/ProviderIcon.tsx'

function artwork(id) {
  const icons = globalThis.__HERON_PROVIDER_ICONS__
  const key = id === 'deepseek-official' || id === 'deepseek-account' ? 'deepseek' : id
  return key && Object.hasOwn(icons, key) ? icons[key] : undefined
}

function ModelMark({ provider, model, placement }) {
  if (placement === 'group') return <span className="heron-ai-model-group" aria-hidden="true" />
  const icon = artwork(model?.metadata?.brand) ?? artwork(model?.id) ?? artwork(provider?.id)
  if (icon) return <ProviderIcon icon={icon} />
  if (provider?.id === 'acp' || provider?.id === 'ag-ui') return <IconAgentPresetOutlineRegular size={16} />
  return <IconDataOutlineRegular size={16} />
}

function ModelLabel({ provider, model, placement }) {
  return placement === 'option' ? model.name : `${provider.name} / ${model.name}`
}

function ModelBadge({ model }) {
  const { accessBadge, disabledReason, credits } = model.metadata ?? {}
  const label = accessBadge ?? (Number.isFinite(credits) ? 'x' + credits.toFixed(2) : null)
  return label && <span title={disabledReason} style={{
    flex: 'none', color: 'var(--dsw-alias-label-secondary)', background: 'var(--dsw-alias-interactive-bg-hover)',
    borderRadius: 4, padding: '1px 5px', fontSize: 11,
  }}>{label}</span>
}

export function installModelMarks(ctx) {
  ctx.effect(() => {
    const style = document.createElement('style')
    style.textContent = `
.heron-ai-model-group{display:none}
[data-menu-group]:has(>[data-menu-group-heading] .heron-ai-model-group)+[data-menu-group]{margin-top:4px;padding-top:4px;border-top:.5px solid var(--dsw-alias-border-l2)}
[data-menu-group]:has(>[data-menu-group-heading] .heron-ai-model-group)>[data-menu-group-heading]{padding-top:8px;padding-bottom:4px;font-size:12px;font-weight:600;color:var(--dsw-alias-label-tertiary)}
.heron-ai-model-provider-setup{display:block;width:100%;min-height:30px;padding:5px 7px 5px 29px;border:0;border-radius:var(--dsw-radius-sm);background:transparent;color:var(--dsw-alias-label-secondary);font:inherit;font-size:12px;text-align:left;cursor:pointer}
.heron-ai-model-provider-setup:hover{background:var(--dsw-alias-interactive-bg-hover);color:var(--dsw-alias-label-primary)}
.heron-ai-model-provider-setup:focus-visible{outline:2px solid var(--dsw-focus-ring-color,var(--dsw-alias-border-l3));outline-offset:-2px}
`
    document.head.append(style)
    return () => style.remove()
  })
  const { list } = ctx.sessions
  const subscribe = listener => list.subscribe(listener)
  const snapshot = () => list.getSnapshot()

  function SessionMark({ sessionId, size = 16 }) {
    const state = useSyncExternalStore(subscribe, snapshot)
    const row = state.byId[sessionId]
    const selection = state.projectionsBySession?.[sessionId]?.values?.modelSelection ?? row?.projectionValues?.modelSelection
    const route = row?.running ? selection?.lastUsed ?? selection?.next : selection?.next ?? selection?.lastUsed
    if (!route) return <IconNewChatOutlineRegular size={size} />
    const icon = (route.provider === 'acp' || route.provider === 'ag-ui' ? artwork(route.model) : undefined) ?? artwork(route.provider)
    const channel = ctx.managedHost.info.models.find(m => m.provider === route.provider && m.model === route.model)
    const label = channel?.providerName || route.provider
    return <span data-heron-ai-session-provider={route.provider}
      title={label + ' · ' + (channel?.modelName || route.model)}
      style={{display: 'inline-flex', flex: 'none', width: size, height: size, alignItems: 'center', justifyContent: 'center'}}>
      {icon ? <ProviderIcon icon={icon} size={size} /> : <span style={{fontSize: size * .65, fontWeight: 600}}>
        {label.slice(0, 2).toUpperCase()}
      </span>}
    </span>
  }

  for (const [name, component] of [
    ['conversation.input.model.icon', ModelMark],
    ['conversation.input.model.label', ModelLabel],
    ['conversation.input.model.badge', ModelBadge],
    ['sidebar.session.row.icon', SessionMark],
    ['better-sidebar.session.icon', SessionMark],
  ]) ctx.slots.inject(name, () => ctx.slots.register({ name, id: 'heron-model-brand' }, component))

  ctx.inject(['settingsShell'], scope => {
    scope.slots.inject('conversation.input.model.provider-setup', () => scope.slots.register({
      name: 'conversation.input.model.provider-setup', id: 'heron-ai-model-provider-setup',
    }, ({ provider, close }) => (
      <button
        type="button"
        role="menuitem"
        className="heron-ai-model-provider-setup"
        aria-label={`配置 ${provider.name} Token`}
        onKeyDown={event => { if (event.key !== 'Escape') event.stopPropagation() }}
        onClick={() => { close(); scope.settingsShell.open('models') }}
      >
        配置 Token
      </button>
    )))
  })

  // Both native hosts already own their navigation, including when resized.
  if (location.hash === '#heron-ai-view=hosted' || location.hash === '#heron-ai-view=dock' || location.hash === '#heron-ai-view=tab' || location.hash === '#heron-ai-view=session' ||
      new URL(location.href).searchParams.get('view') === 'session' || window.__HERON_AI_SESSION_VIEW__) return
  const phoneMedia = matchMedia('(max-width: 767px)')
  const mobileIcon = d => (
    <svg width={20} height={20} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.7} aria-hidden="true">
      <path d={d} strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  )
  ctx.effect(() => {
    const sync = () => document.documentElement.toggleAttribute('data-heron-phone', phoneMedia.matches)
    sync()
    phoneMedia.addEventListener('change', sync)
    return () => {
      phoneMedia.removeEventListener('change', sync)
      document.documentElement.removeAttribute('data-heron-phone')
    }
  })
  function MobileHeader({ renderSlot }) {
    return (
      <div className="heron-ai-mobile-header">
        <button className="heron-ai-mobile-icon" type="button" aria-label="会话列表" onClick={() => {
          const parentMenu = window.__HERON_AI_EMBEDDED__?.showSidebar
          if (parentMenu) parentMenu()
          else ctx.get('layout')?.showSidebar()
        }}>
          {mobileIcon('M4 6h16M4 12h16M4 18h16')}
        </button>
        <span className="heron-ai-mobile-title">AI 助手</span>
        <div className="heron-ai-mobile-header-actions">
          <button className="heron-ai-mobile-icon" type="button" aria-label="设置" onClick={() => {
            const parentSettings = window.__HERON_AI_EMBEDDED__?.openSettings
            if (parentSettings) parentSettings()
            else ctx.get('settingsShell')?.open('general')
          }}>
            {mobileIcon('M4 7h16M4 17h16M8 4v6M16 14v6')}
          </button>
          {renderSlot('heronAI.mobile.header.action', {})}
        </div>
      </div>
    )
  }
  function MobileControls({ commands, fileInput, permission, plan, left, right, model, activity, meter, submit, expanded }) {
    return (
      <div className="heron-ai-mobile-controls">
        {fileInput}
        {!expanded && commands}
        {!expanded && <div className="heron-ai-mobile-permission">{permission}</div>}
        {!expanded && <div className="heron-ai-mobile-extras">{plan}{left}{right}{meter}</div>}
        {!expanded && <div className="heron-ai-mobile-model">{model}</div>}
        <div className="heron-ai-mobile-submit" data-expanded={expanded || undefined}>{activity}{submit}</div>
      </div>
    )
  }
  const MobileModelLabel = ({ model }) => model.name.replace(/^[^/]+\/\s*/, '').trim()
  for (const [name, component] of [
    ['conversation.header.leading', MobileHeader],
    ['conversation.input.controls', MobileControls],
    ['conversation.input.model.label', MobileModelLabel],
  ]) {
    ctx.slots.inject(name, () => {
      let release
      const update = () => {
        const enabled = phoneMedia.matches
        if (enabled && !release) {
          release = ctx.slots.register({
            name, id: 'heron-ai-mobile-presentation', priority: -200,
            ...(name === 'conversation.header.leading' ? { children: { 'heronAI.mobile.header.action': { kind: 'list', scope: 'root' } } } : {}),
          }, component)
        } else if (!enabled && release) {
          release()
          release = undefined
        }
      }
      update()
      phoneMedia.addEventListener('change', update)
      return () => { phoneMedia.removeEventListener('change', update); release?.() }
    })
  }
}
