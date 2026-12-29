import z from '@deepseek-ai/schemastery'
import { pickerModels } from './modelCatalog.js'
import { Config as BrandConfig } from '../clients/brand/schema.mjs'
import { LocaleSettingsSchema } from '../clients/client-locale/locale-settings.ts'
import { ThemeSettingsSchema } from '../clients/client-ui-theme/theme-settings.ts'
import { ChatSettingsSchema } from '../clients/client-ui-chat/chat-settings.ts'
import { ConversationSettingsSchema } from '../clients/client-ui-conversation/submission-settings.ts'

const remote = handler => async (...args) => {
  try { return { ok: true, value: await handler(...args) } }
  catch (e) { return { ok: false, error: { code: e.code || 'maf/settings', message: e.message } } }
}
const permissionOptions = ['read-only', 'workspace-write'].map(value => ({ value, name: value }))
const fullAccess = 'danger-full-access'
const sessionPermissions = host => host.info.gatewayOnly && !host.info.personalRemote && !host.info.sharedRemote ? permissionOptions :
  [...permissionOptions, { value: fullAccess, name: fullAccess }]
const profileNamespace = 'llm-pi-ai'
const schemas = {
  'common-brand': BrandConfig,
  locale: LocaleSettingsSchema,
  'ui-theme': ThemeSettingsSchema,
  'ui-chat': ChatSettingsSchema,
  'ui-conversation': ConversationSettingsSchema,
  'ui-settings': z.object({ enabled: z.boolean().default(false) }),
  'ui-permission': z.object({ fullAccessAcknowledged: z.boolean().default(false) }),
  permission: z.object({ defaultPreset: z.union([...permissionOptions.map(o => o.value), fullAccess]).default('workspace-write') }),
  [profileNamespace]: z.object({ providers: z.dict(z.object({
    baseURL: z.string(), apiKeyEnv: z.string(), api: z.union(['openai-completions', 'openai-responses']),
    models: z.array(z.object({ id: z.string(), contextWindow: z.number(), maxTokens: z.number() }))
  })) })
}

const route = item => item ? { provider: item.provider, model: item.model } : null
const keyRef = name => name.toUpperCase().replace(/[^A-Z0-9]+/g, '_') + '_API_KEY'
function options(host) {
  const rows = host.info.models.filter(m => !m.externalProtocol && !m.gateway)
  const present = new Set(rows.map(m => m.provider))
  return [...rows, ...host.info.channels.filter(m => !present.has(m.provider))]
    .sort((a, b) => Number(!!b.hosted) - Number(!!a.hosted))
}
const groups = host => Map.groupBy(host.info.models, m => m.provider)

function profiles(host) {
  return Object.fromEntries(Array.from(Map.groupBy(options(host), m => m.provider), ([provider, rows]) => {
    const first = rows[0]
    return [provider, {
      ...first.endpoint ? {baseURL: first.endpoint} : {}, api: first.api,
      ...first.hasKey || first.needsKey ? { apiKeyEnv: keyRef(provider) } : {},
      models: rows.filter(m => m.model).map(m => ({ id: m.model, contextWindow: m.window, maxTokens: m.output }))
    }]
  }))
}

function setup(provider, profile, model) {
  return { provider, endpoint: profile.baseURL, api: profile.api, model: model.id,
    window: model.contextWindow, output: model.maxTokens }
}

function installModelDirectory(host) {
  host.defaultModel = () => (host.info.defaultModel && host.info.models.some(m => m.id === host.info.defaultModel)
    ? host.info.defaultModel : host.info.models[0]?.id)
  host.defaultEffort = () => host.info.defaultEffort ?? undefined
  host.modelSelection = chat => {
    const base = route(host.info.models.find(m => m.id === chat.model))
    const next = base && chat.effort ? { ...base, reasoningEffort: chat.effort } : base
    const active = chat.runningSelection
    const lastUsed = active ? { ...route(active), ...(active.reasoningEffort && { reasoningEffort: active.reasoningEffort }) }
      : chat.blank ? null : next
    return chat.dshHistory ? { lastUsed: null, next, requiredExecutor: 'api' } : { lastUsed, next }
  }
  const sharedFull = new Set()
  host.permissionSelection = chat => {
    const protocol = host.info.models.find(m => m.id === chat.model)?.externalProtocol
    if (protocol === 'ag-ui') return undefined
    if (chat.archived) sharedFull.delete(chat.id)
    return { currentValue: sharedFull.has(chat.id) ? fullAccess : chat.permission ?? (chat.readOnly ? 'read-only' : 'workspace-write') }
  }
  const configure = async (id, change) => {
    const chat = await host.api('chats/' + encodeURIComponent(id) + '/configuration', change)
    if (!chat.dshHistory && (change.model != null || change.effort != null)) {
      host.info.defaultModel = chat.model
      host.info.defaultEffort = chat.effort ?? null
    }
    if (host.info.sharedRemote && !host.info.interactiveRemote && change.permission)
      change.permission === fullAccess ? sharedFull.add(id) : sharedFull.delete(id)
    host.publishChat(chat, Boolean(host.info.sharedRemote && !host.info.interactiveRemote && change.permission))
  }
  Object.assign(host.remote.session, {
    modelCatalog: remote(() => {
      const def = host.info.models.find(m => m.id === host.defaultModel()) ?? host.info.models[0]
      const defRoute = route(def)
      const defEffort = host.defaultEffort?.()
      const grouped = groups(host)
      const allGroups = Array.from(grouped, ([id, rows]) => ({ id, name: rows[0].providerName || id,
        models: pickerModels(rows) }))
      if (!host.info.gatewayOnly) {
        for (const ch of host.info.channels ?? []) {
          if (!grouped.has(ch.provider)) allGroups.push({ id: ch.provider, name: ch.providerName || ch.provider, models: [] })
        }
      }
      return {
        default: defRoute ? { ...defRoute, ...(defEffort ? { reasoningEffort: defEffort } : {}) } : { provider: '', model: '' },
        routableProviders: [...grouped.keys()], failures: [],
        groups: allGroups
      }
    }),
    selectModel: remote(({ sessionId, provider, model, reasoningEffort }) => {
      const choice = host.info.models.find(m => m.provider === provider && m.model === model)
      if (!choice) throw Error('模型已不可用，请刷新后重试。')
      const current = host.info.chats.find(c => c.id === sessionId)
      const sameProvider = host.info.models.some(m => m.id === current?.model && m.provider === provider)
      const retain = current?.model !== choice.id && sameProvider &&
        choice.reasoning?.efforts.some(e => e.id === current?.effort)
      return configure(sessionId, { model: choice.id, effort: reasoningEffort ?? (retain ? current.effort : '') })
    }),
    selectPermission: remote(({ sessionId, preset }) => {
      if (!sessionPermissions(host).some(o => o.value === preset)) throw Error('无效的工作区权限。')
      // Both the DSH picker and the slash-command popup require explicit risk acknowledgement.
      const current = host.info.chats.find(c => c.id === sessionId)
      const change = { permission: preset, confirmFullAccess: preset === fullAccess }
      if (host.info.gatewayOnly && current?.blank && !host.info.models.some(m => m.id === current.model)) {
        const model = host.defaultModel()
        if (!model) throw Error('暂无远程可用模型。')
        change.model = model
        change.effort = host.defaultEffort() ?? ''
      }
      return configure(sessionId, change)
    })
  })
  host.remote.llm = {
    listProviders: remote(() => {
      const registered = groups(host)
      for (const channel of host.info.channels ?? []) {
        if (!registered.has(channel.provider)) registered.set(channel.provider, [channel])
      }
      return Array.from(registered, ([id, rows]) => ({ id, name: rows[0].providerName || id }))
    }),
    listConfigurableProviders: remote(() => Array.from(Map.groupBy(options(host), m => m.provider), ([provider, rows]) => {
      const first = rows[0]
      return { provider, displayName: first.providerName ?? provider, declared: first.custom,
        ...first.hosted ? { hosted: true, nativeAuth: { env: [], oauth: true } } : {},
        ...first.notice ? { error: first.notice } : {},
        settingsNs: profileNamespace, settingsPath: ['providers', provider] }
    })),
    discoverModels: remote(async (ns, draft) => {
      if (ns !== profileNamespace || host.info.gatewayOnly) throw Error('请使用本机模型设置。')
      const known = options(host).filter(row => row.provider === draft.provider)
      if (known.length && (!known[0].custom || !draft.baseURL)) {
        return known.map(row => ({ id: row.model, name: row.modelName,
          contextWindow: row.window ?? undefined, maxTokens: row.output ?? undefined }))
      }
      if (!draft.baseURL) return []
      return host.api('models/discover', { endpoint: draft.baseURL, key: draft.apiKey })
    })
  }
  // The credential editor uses a display reference. Only a unique configured endpoint can own a write.
  const resolve = ref => {
    const matches = options(host).filter(m => !m.hosted && keyRef(m.provider) === ref)
    return new Set(matches.map(m => JSON.stringify([m.provider, m.endpoint, m.api]))).size === 1 ? matches[0] : undefined
  }
  const credential = async (ref, key) => {
    const entry = resolve(ref)
    if (!entry || host.info.gatewayOnly) throw Error('无法确定凭据对应的模型渠道。')
    const discover = key != null && host.info.channels.some(c => c.provider === entry.provider && c.endpoint === entry.endpoint)
    if (discover) await host.api('channels/' + entry.provider + '/credential', { key }, 'PUT')
    else if (entry.id) await host.api('models/' + entry.id + '/credential', key == null ? undefined : {key}, key == null ? 'DELETE' : 'PUT')
    await host.refresh()
    host.credentialsChanged(entry.provider)
  }
  host.credentialsChanged = provider => {
    const ref = keyRef(provider)
    host.emit('credentials/record-updated', ref)
    host.emit('credentials/reference-updated', ref)
  }
  host.remote.credentials = {
    describe: remote(refs => Object.fromEntries(refs.map(ref => {
      const entry = resolve(ref)
      return [ref, { configured: !!entry?.hasKey, writable: !!entry && !host.info.gatewayOnly }]
    }))),
    set: remote(credential),
    unset: remote(ref => credential(ref, null))
  }
}

function installApproval(ctx, host) {
  // Hold the native parent scope while it runs. DSH can then mark a background row
  // as awaiting approval even when the user switches tabs or closes the view.
  ctx.inject(['sessions'], scope => scope.effect(() => {
    const { sessions } = scope
    const retained = new Map()
    let disposed = false
    function sync() {
      if (disposed) return
      const { ids, byId } = sessions.list.getSnapshot()
      for (const [id, ref] of retained) {
        if (byId[id]?.running) continue
        retained.delete(id)
        ref.release()
      }
      for (const id of ids) {
        if (!byId[id].running || byId[id].parentId || retained.has(id)) continue
        retained.set(id, sessions.retain(id, { source: 'gateway' }))
      }
    }
    // retain/release also update the catalog. Reconcile after the current publication.
    const stop = sessions.list.subscribe(() => queueMicrotask(sync))
    sync()
    return () => {
      disposed = true
      stop()
      for (const ref of retained.values()) ref.release()
      retained.clear()
    }
  }, 'MAF parent approval scopes'))

  const active = new Map()
  host.approval = (chat, pending) => {
    const last = active.get(chat.id)
    if (last && pending && last.id === pending.id && last.turn === chat.active) return
    last?.controller.abort()
    active.delete(chat.id)
    if (!pending || !chat.active) return
    const controller = new AbortController()
    const turn = chat.active
    active.set(chat.id, { id: pending.id, turn, controller })
    const { signal } = controller
    const answer = async () => {
      let display = pending.arguments
      try {
        const args = JSON.parse(display)
        const patchHeader = typeof args?.input === 'string'
          ? args.input.split(/\r?\n/).find(line => /^\*\*\* (?:Add|Update|Delete) File:/.test(line))?.replace(/^\*\*\*\s*/, '')
            ?? args.input.split(/\r?\n/).find(line => line.trim())?.slice(0, 160)
          : undefined
        display = [args?.command, args?.cmd, args?.input?.command, args?.input?.cmd,
          args?.input?.CommandLine, args?.input?.commandLine, args?.title, patchHeader]
          .find(value => typeof value === 'string' && value.trim()) ?? JSON.stringify(args)
      } catch { /* External approvals may already be plain text. */ }
      const owner = !pending.child ? '' : pending.child.id.startsWith('codex-')
        ? pending.child.name + ' · ' : pending.child.name + ' (' + pending.child.id.slice(0, 8) + ') · '
      const result = await host.emitScoped(chat.id, 'approval/request', {
        toolName: pending.tool, callId: turn + '/' + pending.callID,
        reason: owner + pending.tool + ' · ' + display, signal
      }, () => 'rejected')
      if (signal.aborted) return
      if (result !== 'allowed-once' && result !== 'rejected') {
        active.delete(chat.id)
        return
      }
      await host.api('chats/' + chat.id + '/turns/' + turn + '/approve',
        { challenge: pending.id, allow: result === 'allowed-once' })
    }
    void answer().catch(() => {
      if (signal.aborted) return
      active.delete(chat.id)
      // A stale or failed approval may be retried only if the server still reports it.
      void host.refresh().catch(() => {})
    })
  }
  ctx.effect(() => () => {
    for (const entry of active.values()) entry.controller.abort()
    active.clear()
  }, 'MAF approval lifetime')
}

function installPluginInventory(host) {
  const entries = () => host.info.plugins.map(p => ({
    entryId: p.name, moduleName: p.name, enabled: p.enabled, fiberPhase: p.enabled ? 'active' : null,
    meta: { title: p.title || p.name }, ...p.required ? { readOnlyReason: 'unaddressable' } : { patchId: p.name }
  }))
  host.remote.pluginInventory = { list: remote(() => ({ managementAvailable: true, entries: entries() })) }
}

export async function installSettings(ctx, host) {
  const { remote: services } = host
  globalThis.__DSH_MODELS_ONBOARDING__ = {
    providerIcons: globalThis.__HERON_PROVIDER_ICONS__,
    credentialOnboarding: !!host.info.deepSeekAccount, welcomeNotice: false, hiddenProviders: ['acp', 'codex', 'cursor', 'agy', 'ag-ui'],
    credentialOnlyProviders: [...new Set(options(host).filter(m => !m.custom).map(m => m.provider))]
  }
  let preferences = await host.api('preferences')
  host.reloadPreferences = async () => {
    preferences = await host.api('preferences')
    host.emit('settings/document-updated')
    host.emit('permission-presets/catalog-changed')
  }
  const hostLabel = globalThis.__HERON_HOST_THEMES__?.[host.info.hostIntegration]
  let theme = host.info.theme === 'dark' ? 'dark' : 'light'
  function applyTheme(next) {
    if (!next || next === theme) return
    theme = next
    host.emit('settings/document-updated')
  }
  ctx.provide('heronAIThemes', {
    updateExternal: id => applyTheme({ 'heron-ai-warm-jade': 'light', 'heron-ai-ink-jade': 'dark' }[id])
  })
  let generation = 0
  let models = JSON.stringify(host.info.models)
  const read = ns => {
    const isModel = ns === profileNamespace
    const base = isModel ? { providers: profiles(host) } : ns === 'locale' ? { preference: 'zh' }
      : ns === 'common-brand' ? { profile: globalThis.__DSH_BRAND__.profile }
      : ns === 'ui-theme' ? { preference: hostLabel ? 'host' : theme, hostLabel: hostLabel || '', hostMode: theme } : {}
    const stored = isModel ? base : preferences.values[ns] || {}
    const user = ns === 'permission' && host.info.gatewayOnly && stored.defaultPreset === fullAccess ? {} : stored
    return { ns, revision: isModel ? generation : preferences.revision, autoGenerate: false, applies: 'live',
      schema: schemas[ns].toJSON(), value: schemas[ns]({ ...base, ...user }), user, base, secrets: [] }
  }
  host.defaultPermission = () => read('permission').value.defaultPreset
  globalThis.__DSH_PERMISSION_PRESET_OPTIONS__ = { colors: { [fullAccess]: '#eb8d55' }, rememberFullAccess: !host.info.gatewayOnly }
  services.permissionPresets = { catalog: remote(() => ({
    options: sessionPermissions(host), defaultOptions: host.info.gatewayOnly ? permissionOptions : sessionPermissions(host), defaultPreset: host.defaultPermission()
  })) }
  services.settings = {
    describe: remote(() => ({
      writable: true, hasDocument: false,
      namespaces: Object.keys(schemas).filter(ns => !host.info.gatewayOnly || ns !== profileNamespace).map(read)
    })),
    mutate: remote(async (ns, ops, revision) => {
      if (!Object.hasOwn(schemas, ns)) throw Error('无效的设置项。')
      const previous = read(ns)
      if (revision != null && previous.revision !== revision)
        throw Object.assign(Error('设置已更新，请重试。'), { code: 'settings/conflict' })
      const schema = ctx.get('settingsSchema')
      let next = previous.user
      for (const { op, path, value } of ops) {
        if (!path.length || path.some(p => ['__proto__', 'constructor', 'prototype'].includes(p))) throw Error('无效的设置路径。')
        if (op === 'set') next = schema.setPath(next, path, value)
        else if (op === 'unset') next = schema.deletePath(next, path)
        else throw Error('无效的设置操作。')
      }
      schemas[ns](next)
      if (ns === profileNamespace) {
        const provider = ops[0]?.path[1]
        if (host.info.gatewayOnly || !provider || ops.some(o => o.path[0] !== 'providers' || o.path[1] !== provider))
          throw Error('请选择一个可用的本机渠道。')
        if (host.info.models.some(m => m.provider === provider && !m.custom))
          throw Error('内置渠道由宿主提供，请通过独立渠道添加模型。')
        const profile = next.providers[provider]
        const before = previous.user.providers[provider]
        if (!profile?.models?.length || before && (before.api !== profile.api || before.baseURL !== profile.baseURL ||
            before.models.some(m => !profile.models.some(n => n.id === m.id))))
          throw Error('请保留现有模型及其地址，或添加新渠道。')
        for (const model of profile.models) await host.api('models', setup(provider, profile, model))
        await host.refresh()
      } else {
        try { preferences = await host.api('preferences', { namespace: ns, value: next, revision: preferences.revision,
          confirmFullAccess: ns === 'permission' && !host.info.gatewayOnly && next.defaultPreset === fullAccess }) }
        catch (error) { preferences = await host.api('preferences'); throw error }
        if (ns === 'permission') host.emit('permission-presets/catalog-changed')
      }
      host.emit('settings/document-updated')
      return read(ns)
    }),
  }
  installModelDirectory(host)
  installPluginInventory(host)
  installApproval(ctx, host)
  ctx.effect(() => host.subscribe(() => {
    const next = JSON.stringify(host.info.models)
    if (next === models) return
    models = next
    generation++
    host.emit('llm/adapters-updated')
    host.emit('settings/document-updated')
  }), 'MAF model directory')
  ctx.effect(() => {
    const change = event => {
      if (event.source !== window || typeof event.data !== 'string' || !/^heron-ai-theme:(dark|light)$/.test(event.data)) return
      applyTheme(event.data.split(':')[1])
    }
    window.addEventListener('message', change)
    return () => window.removeEventListener('message', change)
  }, 'MAF host theme')
}
