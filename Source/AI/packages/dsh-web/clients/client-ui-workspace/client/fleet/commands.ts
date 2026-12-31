import { createElement } from 'react'
import { FleetMark } from './FleetAppearance.tsx'
import type { Context } from '@deepseek-ai/cordis'
import type { CommandContribution } from '@deepseek-ai/dsh-client-ui-commands/client'
import type { InputTriggerCandidate, InputTriggerSource } from '@deepseek-ai/dsh-client-ui-input-trigger/client'
import {
  IconAgentPresetOutlineRegular, IconBranchOutlineRegular, IconLayersOutlineRegular, IconPaperPlaneOutlineRegular,
  IconPlusOutlineRegular, IconUserOutlineRegular, IconUsersOutlineRegular,
} from '@deepseek-ai/dsh-client-ui-primitives'
import { details, listedChat, matchesChat, service, type Chat, type FleetService, type Label } from './store.ts'

function* contacts(fleet: FleetService, sender: string) {
  const own = fleet.group(sender)
  if (own) {
    for (const id of [own.leader, ...own.members]) {
      const chat = fleet.chats.get(id)
      if (chat && id !== sender) yield chat
    }
  }
  for (const chat of fleet.chats.values()) {
    if (chat.id !== sender && (!own || fleet.group(chat.id)?.id !== own.id)) yield chat
  }
}

function availableContact(fleet: FleetService, sender: string, chat?: Chat): chat is Chat {
  return !!chat && chat.id !== sender && !chat.active && !chat.queued?.length && listedChat(fleet, chat)
}

/** The + launcher opens the command source, so each action has a single registration. */
export function registerFleetCommands(ctx: Context) {
  const fleet = service()
  if (!fleet) return
  const main = (id: string) => fleet.group(id)?.leader === id
  const idle = (id: string) => {
    const chat = fleet.chats.get(id)
    return !!chat && !chat.active && !chat.queued?.length
  }
  const contact = (sessionId: string) => fleet.show({ mode: 'contact', sessionId })

  ctx.inject(['commandUi'], scope => {
    const command = (name: string, icon: CommandContribution['icon'], label: Label | ((id: string) => Label),
      available: (id: string) => boolean, run: (id: string) => void) => {
      scope.effect(() => scope.commandUi.register({
        section: 'Fleet', name, icon,
        label: ({ sessionId }) => fleet.t(typeof label === 'function' ? label(sessionId) : label),
        available: ({ sessionId }) => fleet.chats.has(sessionId) && available(sessionId),
        ui: { kind: 'action', run: ({ sessionId }) => run(sessionId) },
      }), 'Fleet /' + name)
    }
    command('fleet', IconLayersOutlineRegular, id => fleet.group(id) ? 'manage' : 'create',
      () => true, sessionId => {
        const group = fleet.group(sessionId)
        fleet.show(group ? { mode: 'manage', id: group.id, sessionId } : { mode: 'create', sessionId })
      })
    command('fleet-join', IconPlusOutlineRegular, 'join',
      id => !fleet.group(id) && fleet.groups.length > 0, sessionId => fleet.show({ mode: 'join', sessionId }))
    command('fleet-main', IconBranchOutlineRegular, 'back',
      id => !!fleet.group(id) && !main(id), id => { void fleet.open(fleet.group(id)!.leader) })
    command('fleet-assign', IconUsersOutlineRegular, 'assign',
      id => main(id) && idle(id) && !!fleet.group(id)?.members.length,
      sessionId => fleet.show({ mode: 'assign', sessionId, id: fleet.group(sessionId)?.id }))
    command('fleet-solo', IconUserOutlineRegular, 'solo',
      id => main(id) && idle(id) && fleet.choice(id)?.kind !== 'solo',
      id => fleet.choose(id, { kind: 'solo', targets: [] }))
    command('fleet-auto', IconAgentPresetOutlineRegular, 'auto',
      main, id => fleet.choose(id, null))
    command('fleet-contact', IconPaperPlaneOutlineRegular, 'contact', idle, contact)
  })

  ctx.inject(['inputTriggers', 'sessions'], scope => {
    const source: InputTriggerSource = {
      name: 'fleet', trigger: '@', order: 10, showGroupTitle: false,
      async candidates({ sessionId }, { query, quoted, drilled }) {
        if (quoted || drilled || !idle(sessionId)) return []
        const key = query.trim().toLowerCase().replace(/^fleet(?::|$)/, '')
        const rows: InputTriggerCandidate[] = []
        for (const chat of contacts(fleet, sessionId)) {
          if (!availableContact(fleet, sessionId, chat) || !matchesChat(fleet, chat, key)) continue
          const group = fleet.group(chat.id)
          const role = group?.leader === chat.id ? fleet.t('main') : group?.name ?? fleet.t('other')
          rows.push({
            name: fleet.name(chat.id) || fleet.t('untitled'), value: chat.id, section: 'Fleet',
            description: [role, details(fleet, chat)].filter(Boolean).join(' · '),
            icon: group?.leader === chat.id ? ({ size }) => createElement(FleetMark, { value: group, size }) : 'session',
          })
          // Limit rendered options, not the searchable directory.
          if (rows.length >= 40) break
        }
        return rows
      },
      onPick({ session: { sessionId }, span, candidate }) {
        const target = candidate.value && fleet.chats.get(candidate.value)
        if (!idle(sessionId) || !target || !availableContact(fleet, sessionId, target)) return
        const session = scope.sessions.scope(sessionId)
        if (!session || !session.bail(session, 'slash/input-consume-token', { guard: { kind: 'span', span } })) return
        fleet.choose(sessionId, { kind: 'contact', targets: [target.id] })
        return 'handled'
      },
    }
    scope.effect(() => scope.inputTriggers.registerSource(source), 'Fleet @ contact')
  })
}
