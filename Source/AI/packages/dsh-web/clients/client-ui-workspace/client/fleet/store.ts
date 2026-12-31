import { useSyncExternalStore } from 'react'
import { zh } from './labels.ts'

export type Label = keyof typeof zh
export type FleetAppearance = {
  color?: string | null
  icon?: string | null
  iconLabel?: { text?: string | null; color?: string | null; emoji?: string | null } | null
}
export type Fleet = FleetAppearance & { id: string; name: string; leader: string; members: string[] }
export type Chat = { id: string; title: string; model: string; workspace: string; blank?: boolean; active?: string; queued?: unknown[] }
export type Model = { id: string; provider: string; model: string; providerName: string; modelName: string; externalProtocol?: string }
export type Dialog = {
  mode: 'create' | 'add' | 'manage' | 'rename' | 'join' | 'lead' | 'remove' | 'dissolve' | 'contact' | 'assign'
  id?: string
  sessionId?: string
}
export type Choice = { kind: 'contact' | 'assign' | 'solo'; targets: string[]; groupID?: string }
export type Receipt = {
  sessionID: string; turnID: string; name: string; status: 'queued' | 'running' | 'completed' | 'busy' | 'failed' | 'cancelled'
  task: string; result?: string; manual?: boolean; async?: boolean; lookup?: string; via?: { sessionID: string; name: string }
}
export type FleetService = {
  t(key: Label): string
  groups: Fleet[]
  chats: Map<string, Chat>
  models: Model[]
  workspaces: { id: string; name: string; path: string }[]
  defaultWorkspace(): string
  defaultModel(): string
  dialog?: Dialog
  group(id: string): Fleet | undefined
  name(id: string): string | undefined
  choose(id: string, choice: Choice | null): void
  choice(id: string): Choice | undefined
  refs(id: string): string[]
  addRef(id: string, target: string): void
  removeRef(id: string, target: string): void
  clearRefs(id: string): void
  open(id: string): Promise<void>
  update(command: object): Promise<Fleet>
  createChat(workspace: string, model: string, name: string, temporaryTitle: boolean): Promise<string>
  show(dialog?: Dialog): void
  subscribe(fn: () => void): () => void
  version(): number
  changed(): void
  receipts(key: string): Receipt[] | undefined
  watch(key: string, fn: () => void): () => void
}

// The bridge and DSH clients are bundled independently.
export function service(): FleetService | undefined {
  return (globalThis as { heronFleet?: FleetService }).heronFleet
}
const noop = () => () => {}
const initial = () => 0
export function useFleet() {
  const fleet = service()
  useSyncExternalStore(fleet?.subscribe ?? noop, fleet?.version ?? initial)
  return fleet
}
export function modelLabel(model?: Model) {
  return model ? [...new Set([model.providerName, model.modelName].filter(Boolean))].join(' · ') : ''
}
/** Keep the command menu and the dialog on the same session roster. */
export function listedChat(fleet: FleetService, chat: Chat): boolean {
  return !!fleet.group(chat.id) || !chat.blank || !!chat.active || !!chat.queued?.length ||
    (!!chat.title && chat.title !== zh.untitled && chat.title !== fleet.t('untitled'))
}

export function matchesChat(fleet: FleetService, chat: Chat, query: string) {
  return !query || [fleet.name(chat.id), chat.title, fleet.group(chat.id)?.name, chat.workspace,
    chat.id, details(fleet, chat)].join(' ').toLowerCase().includes(query)
}

export function details(fleet: FleetService, chat: Chat) {
  return [modelLabel(fleet.models.find(m => m.id === chat.model)) || chat.model,
    fleet.workspaces.find(w => w.path === chat.workspace)?.name || chat.workspace].filter(Boolean).join('  /  ')
}
