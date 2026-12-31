// One directory per host. Selections belong to the composer of a single session,
// while receipts are cached only for the lifetime of its existing journal stream.
export function installFleet(ctx, host) {
  const { info, api } = host
  if (!Array.isArray(info.fleets)) return
  const subscribers = new Set(), choices = new Map(), refs = new Map(), journals = new Map(), receiptListeners = new Map()
  let ui, dialog, version = 0
  let groups, bySession, chats
  function notify() {
    version++
    for (const fn of subscribers) fn()
  }
  function index() {
    groups = info.fleets ?? []
    bySession = new Map()
    for (const g of groups)
      for (const id of [g.leader, ...g.members]) bySession.set(id, g)
    chats = new Map(info.chats.filter(c => !c.parentSessionId && !c.dshHistory && !c.archived).map(c => [c.id, c]))
    // A refresh must never redirect a draft to the local agent or remove an explicit reference.
    // Preserve selection identity across refreshes while a send is in flight.
    for (const id of choices.keys()) if (!chats.has(id)) choices.delete(id)
    for (const id of refs.keys()) if (!chats.has(id)) refs.delete(id)
    notify()
  }
  index()
  ctx.inject(['uiWorkspace', 'sessions'], scope => {
    ui = scope
    scope.effect(() => () => { if (ui === scope) ui = undefined }, 'Fleet navigation')
  })
  const stop = host.subscribe(index)
  function notifyReceipt(key) {
    for (const fn of receiptListeners.get(key) ?? []) fn()
  }
  const fleet = {
    t: key => key,
    subscribe(fn) { subscribers.add(fn); return () => subscribers.delete(fn) },
    version: () => version,
    get groups() { return groups },
    get chats() { return chats },
    get workspaces() { return info.workspaces },
    get models() { return info.models },
    defaultWorkspace: () => host.defaultWorkspace(),
    defaultModel: () => host.defaultModel(),
    get dialog() { return dialog },
    changed: notify,
    group: id => bySession.get(id),
    name(id) {
      const g = bySession.get(id)
      return g?.leader === id ? g.name : chats.get(id)?.title
    },
    show(input) {
      dialog = input
      notify()
      return true
    },
    async open(id) {
      if (!ui) return
      if (!ui.sessions.list.getSnapshot().byId[id]) {
        await host.refresh()
        await ui.sessions.refresh()
      }
      if (ui.sessions.list.getSnapshot().byId[id]) ui.uiWorkspace.openSession(id)
    },
    async createChat(workspace, model, title, temporaryTitle) {
      const chat = await api('chats', { workspace, model, useDefaultPermission: info.chatAccess.interactive,
        readOnly: host.defaultPermission() === 'read-only', orchestrate: false })
      if (title) await api('chats/' + chat.id, { title, temporaryTitle }, 'PATCH')
      return chat.id
    },
    async update(body) {
      try {
        return await api('fleets', body)
      } finally {
        await host.refresh()
        window.chrome?.webview?.postMessage(JSON.stringify({ event: 'heron-ai-fleets-changed' }))
      }
    },
    choice: id => choices.get(id),
    choose(id, choice) {
      if (choice) choices.set(id, choice)
      else choices.delete(id)
      notify()
    },
    refs: id => refs.get(id) ?? [],
    validate(id, choice, references) {
      const group = bySession.get(id)
      if (references.some(key => !chats.has(key)) || choice?.targets.some(key => !chats.has(key)) ||
          (choice && choice.kind !== 'contact' && (group?.leader !== id || group.id !== choice.groupID ||
            choice.targets.some(key => !group.members.includes(key)))))
        throw Error(fleet.t('unavailable'))
    },
    addRef(id, target) {
      const current = refs.get(id) ?? []
      if (target === id || current.includes(target) || current.length >= 16) return
      refs.set(id, [...current, target])
      notify()
    },
    removeRef(id, target) {
      const current = refs.get(id)
      if (!current) return
      const next = current.filter(x => x !== target)
      if (next.length) refs.set(id, next)
      else refs.delete(id)
      notify()
    },
    clearRefs(id) {
      if (!refs.delete(id)) return
      notify()
    },
    publish(chat) {
      if (chat.archived || chat.dshHistory || chat.parentSessionId) chats.delete(chat.id)
      else chats.set(chat.id, chat)
      if (bySession.has(chat.id) || dialog) notify()
    },
    watch(key, fn) {
      if (!receiptListeners.has(key)) receiptListeners.set(key, new Set())
      const listeners = receiptListeners.get(key)
      listeners.add(fn)
      return () => {
        listeners.delete(fn)
        if (!listeners.size) receiptListeners.delete(key)
      }
    },
    receipts: key => journals.get(key.split('/')[0])?.get(key),
    follow(id) {
      const records = new Map()
      journals.set(id, records)
      return {
        observe(rounds) {
          if (journals.get(id) !== records) return
          for (const round of rounds) {
            if (!round.deliveries?.length) continue
            const key = id + '/' + round.id
            const previous = records.get(key)
            if (previous?.length === round.deliveries.length && previous.every((p, i) =>
              p.turnID === round.deliveries[i].turnID && p.status === round.deliveries[i].status)) continue
            records.set(key, round.deliveries)
            notifyReceipt(key)
          }
        },
        release() { if (journals.get(id) === records) journals.delete(id) },
      }
    },
  }
  host.fleet = globalThis.heronFleet = fleet
  ctx.effect(() => () => {
    stop()
    if (globalThis.heronFleet === fleet) delete globalThis.heronFleet
  }, 'Fleet directory')
}
