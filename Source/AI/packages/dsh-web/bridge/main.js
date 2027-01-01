// Installed as a browser-side Cordis plugin by the original DSH Web loader.
// The renderer, Slots, SessionController and their generation-aware streams are upstream.
import { RemoteStream } from '@gateway/remote-stream.ts'
import { remoteErrorOf, RemoteError } from '@deepseek-ai/dsh-typert-protocol'
import { api, directoryChanges, follow, remoteHost } from './api.js'
import { installAccount } from './account.js'
import { installSessions } from './session.js'
import { installSettings } from './settings.js'
import { installWorkspaces } from './workspaces.js'
import { installFiles } from './files.js'
import { installCapabilities } from './capabilities.js'
import { installFacade } from './facade.js'
import { installFleet } from './fleet.js'
import { installTerminal } from './terminal.js'
import { installArchivedPicker } from './archived-picker.js'
import { installSkillPicker } from './skill-picker.js'

export { RemoteSnapshotStream } from '@gateway/snapshot-stream.ts'
export { RemoteJournalStream } from '@gateway/journal-stream.ts'
export { RemoteStreamCarrierError } from '@gateway/stream-client.ts'
export const isRemoteFailure = error => remoteErrorOf(error) !== undefined
export const inject = ['typert']

globalThis.__DSH_DEFERRED_AGENT__ = true
globalThis.__DSH_REMOTE_ACCESS__ = { type: 'baseline', owner: true }

function source(value) {
  const updates = new Set()
  return {
    getSnapshot: () => value,
    subscribe(listener) { updates.add(listener); return () => updates.delete(listener) },
    replace(next) {
      if (next === value) return
      value = next
      for (const listener of updates) listener()
    }
  }
}

// Only the local UI's Bearer-authenticated JSON and SSE requests can reach MAF.
// A missing DSH service reports a failure, never a fabricated success.
async function bootstrap() {
  const info = await api('bootstrap')
  // An embedded peer may still advertise the previous bootstrap contract.
  if (!info.chatAccess) {
    const interactive = !info.gatewayOnly
    info.chatAccess = { interactive, workspace: interactive, canConfirm: interactive,
      remote: Boolean(info.personalRemote || info.sharedRemote) }
  }
  return info
}

function createHost(ctx, info) {
  const events = new Map()
  const state = source('connected')
  const facts = { home: info.workspaces[0]?.path ?? '', isLoopback: true }
  const generation = source({ id: 1, host: facts })
  const connection = { generation, state, interactions: 'answer', isLoopback: true,
    async reconnect() {
      try {
        await host.refresh()
        generation.replace({ id: generation.getSnapshot().id + 1, host: facts })
        state.replace('connected')
        ctx.emit('connection/reset')
      } catch { state.replace('disconnected') }
    }
  }
  function dispatch(subject, key, args) {
    let result
    for (const handler of events.get(key) ?? []) {
      const value = handler.apply(subject, args)
      if (value !== undefined) result = value
    }
    return result
  }
  const subscriptions = new Set()
  let tail = Promise.resolve()
  const host = {
    api, follow, connection, info,
    emit: (key, ...args) => dispatch(ctx, key, args),
    emitScoped(sessionId, key, ...args) {
      const binding = ctx.get('sessions')?.scope(sessionId)
      if (binding) return dispatch(binding, key, args)
    },
    subscribe(fn) { subscriptions.add(fn); return () => subscriptions.delete(fn) },
    refresh() {
      const load = async () => {
        Object.assign(info, await bootstrap())
        for (const notify of subscriptions) notify(info)
        return info
      }
      tail = tail.then(load, load)
      return tail
    },
    async *snapshots(signal, read) {
      let wake, dirty = false
      const changed = () => { dirty = true; wake?.() }
      const release = host.subscribe(changed)
      signal.addEventListener('abort', changed)
      try {
        yield read(true)
        while (!signal.aborted) {
          if (!dirty) await new Promise(resolve => { wake = resolve })
          if (signal.aborted) break
          dirty = false
          wake = undefined
          yield read(false)
        }
      } finally {
        release()
        signal.removeEventListener('abort', changed)
      }
    }
  }
  const exposed = new Set()
  function publish(namespace) {
    if (exposed.has(namespace)) return
    exposed.add(namespace)
    ctx.provide('remote.' + namespace, host.remote[namespace])
  }
  host.remote = {
    $host: facts,
    $stream: options => new RemoteStream(connection, options),
    $on(name, fn) {
      if (!events.has(name)) events.set(name, new Set())
      const listeners = events.get(name)
      listeners.add(fn)
      return () => listeners.delete(fn)
    },
    async $mount(contribution) {
      const namespaces = new Set()
      for (const { namespace, method, mode } of contribution.descriptors) {
        const target = host.remote[namespace] ??= {}
        namespaces.add(namespace)
        if (method in target) continue
        const unavailable = () => new RemoteError('gateway/invocation-unavailable', '此宿主未提供 ' + namespace + '/' + method, {})
        target[method] = mode == null ? async () => ({ ok: false, error: unavailable() })
          : async function* () { throw unavailable() }
      }
      for (const name of namespaces) publish(name)
      return async () => {}
    },
    remoteAccess: { follow: signal => host.snapshots(signal, () => globalThis.__DSH_REMOTE_ACCESS__) },
  }
  host.publish = () => {
    for (const name of Object.keys(host.remote)) if (!name.startsWith('$')) publish(name)
    ctx.provide('connection', connection)
    ctx.provide('remote', host.remote)
  }
  return host
}

export async function apply(ctx) {
  const host = createHost(ctx, await bootstrap())
  await installWorkspaces(ctx, host)
  installFiles(ctx, host)
  if (!remoteHost && host.info.historySources?.length) {
    const threads = source => 'history/' + encodeURIComponent(source) + '/threads'
    const history = {
      get sources() { return host.info.historySources },
      async list(source, signal) {
        const groups = await api(threads(source), undefined, 'GET', signal)
        const saved = new Set(host.info.chats.filter(c => !c.archived && c.historySource === source && c.historyThread)
          .map(c => c.historyThread))
        for (const group of groups) for (const thread of group.threads) thread.imported = saved.has(thread.id)
        return groups
      },
      async importThreads(source, selection, signal) {
        const saved = Object.create(null)
        try {
          for (let i = 0; i < selection.length; i += 8) {
            signal.throwIfAborted()
            Object.assign(saved, await api(threads(source) + '/import', selection.slice(i, i + 8), 'POST', signal))
          }
        } finally {
          await host.refresh()
        }
        return saved
      },
      async open(source, id, signal) {
        const result = await api(threads(source) + '/' + encodeURIComponent(id) + '/open', {}, 'POST', signal)
        if (result.id) await host.refresh()
        return result
      },
      pick: host.info.localPicker ? async () => {
        const result = await host.remote.directoryPicker.pick()
        if (!result.ok) throw result.error
        if (!result.value) return false
        await host.refresh()
        return true
      } : undefined,
    }
    globalThis.heronAgentHistory = history
    ctx.effect(() => () => {
      if (globalThis.heronAgentHistory === history) delete globalThis.heronAgentHistory
    }, 'Local agent history')
  }
  installFleet(ctx, host)
  await installSessions(ctx, host)
  await installSettings(ctx, host)
  installAccount(host)
  ctx.provide('managedHost', { api, directoryChanges, unboundWorkspaceId: host.unboundWorkspaceId,
    toolEvents: host.toolEvents, credentialsChanged: host.credentialsChanged, refresh: host.refresh,
    feedbackAvailable: host.feedbackAvailable, get info() { return host.info } })
  installCapabilities(ctx, host)
  installSkillPicker(ctx, host)
  if (host.info.terminalSupported) installTerminal(ctx, host)
  host.publish()
  if (host.info.pendingHistory) ctx.effect(() => {
    const controller = new AbortController()
    const { signal } = controller
    void api('history/ready', undefined, 'GET', signal).then(() => {
      if (!signal.aborted && host.info.pendingHistory) return host.refresh()
    }).catch(error => { if (!signal.aborted) console.warn('History import', error) })
    return () => controller.abort()
  }, 'History import')
  ctx.effect(() => {
    let timer, checking = false
    const controller = new AbortController()
    function schedule() {
      if (!controller.signal.aborted && host.info.pendingLocalModels > 0 && !timer && !checking)
        timer = setTimeout(check, 500)
    }
    async function check() {
      timer = undefined
      checking = true
      try {
        const pending = await api('models/pending', undefined, 'GET', controller.signal)
        if (!controller.signal.aborted && pending !== host.info.pendingLocalModels) await host.refresh()
      } catch (error) {
        if (!controller.signal.aborted) console.warn('Host model discovery', error)
      } finally {
        checking = false
        schedule()
      }
    }
    const unsubscribe = host.subscribe(schedule)
    schedule()
    return () => { controller.abort(); clearTimeout(timer); unsubscribe() }
  }, 'Host model discovery')
  if (!remoteHost && host.info.hmr) ctx.inject(['modules'], scope => {
    const controller = new AbortController()
    const entries = scope.modules.entries
    // Mark the revision before applying it. Replacing the bridge starts another poll.
    const seen = entries.developmentRevisions
    let timer
    async function poll() {
      try {
        for (const { id, rev } of await api('dev/hmr', undefined, 'GET', controller.signal)) {
          if (controller.signal.aborted) return
          if (seen.get(id) === rev) continue
          seen.set(id, rev)
          try {
            if (id === '@heron-ai/shell-views') {
              if (!await scope.serial('web/reload-views', rev)) {
                seen.delete(id)
                continue
              }
            } else await entries.reload(id, rev)
            console.info('[HMR] updated', id, rev)
          } catch (error) {
            console.warn('[HMR]', id, error)
          }
        }
      } catch (error) {
        if (!controller.signal.aborted) console.warn('[HMR]', error)
      } finally {
        if (!controller.signal.aborted) timer = setTimeout(poll, 750)
      }
    }
    scope.effect(() => {
      void poll()
      return () => { controller.abort(); clearTimeout(timer) }
    }, 'Development Web HMR')
  })
  if (!host.info.models.length && host.info.chatAccess.interactive && !host.info.chatAccess.remote && !host.info.pendingLocalModels)
    ctx.inject(['settingsShell'], shell => { shell.settingsShell.open('models') })
  if (!remoteHost) {
    installArchivedPicker(ctx, host)
    const services = ['uiWorkspace', 'conversation', 'sessions']
    if (location.hash === '#heron-ai-view=hosted' || location.hash === '#heron-ai-view=dock' || location.hash === '#heron-ai-view=tab')
      services.push('settingsShell', 'contextMenus', 'workspaces')
    ctx.inject(services, view => installFacade(view, host))
  }
}
