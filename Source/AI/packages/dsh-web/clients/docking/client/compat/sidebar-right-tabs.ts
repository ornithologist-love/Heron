import { notifySubscribers } from '@deepseek-ai/dsh-client-store'
import type {
  SidebarRightGuideBox, SidebarRightTabClaim, SidebarRightTabDefinition, SidebarRightTabPriority,
} from '@deepseek-ai/dsh-client-ui-sidebar-right/client'
import picomatch from 'picomatch/posix'

const ranks = { extension: 3, builtin: 2, fallback: 1 }

interface Registration {
  definition: SidebarRightTabDefinition
  band: SidebarRightTabPriority
  matchers: readonly { length: number; match(address: string, path: string | undefined): boolean }[]
}

interface ExplicitTab {
  definition: SidebarRightTabDefinition
  enabled: boolean
}

function uriPath(address: string): string | undefined {
  try { return new URL(address).pathname } catch { return undefined }
}

/** The definition ledger. Slot declarations and rendering belong to the tab host. */
export class SidebarRightTabs {
  private readonly registrations = new Map<string, Registration>()
  private readonly listeners = new Set<() => void>()
  private active = new Map<string, Registration>()
  private definitions: readonly SidebarRightTabDefinition[] = []
  private guideBoxes: readonly SidebarRightGuideBox[] = []

  constructor(
    private readonly lookupExplicitTab?: (kind: string) => ExplicitTab | undefined,
    private readonly subscribeExplicitTabs?: (listener: () => void) => () => void,
  ) {}

  register(definition: SidebarRightTabDefinition): () => void {
    const { id, kind, guide = [], priority: band = 'extension', patterns = [] } = definition
    if (new Set(guide.map(entry => entry.id)).size !== guide.length) {
      throw new Error(`sidebarRight: duplicate guide entry id in "${id}"`)
    }
    if (this.registrations.has(id)) throw new Error(`sidebarRight: tab type id "${id}" is already registered`)
    const held = this.active.get(kind)
    const taken = [...this.registrations.values()].some(entry => entry.definition.kind === kind && entry.band === band)
    if (held && (taken || band === 'fallback' || held.band === 'fallback')) {
      throw new Error(`sidebarRight: tab kind "${kind}" is already registered (${held.band})`)
    }
    const registration: Registration = {
      definition,
      band,
      matchers: patterns.map(pattern => {
        const whole = pattern.includes(':')
        const test = picomatch(pattern, { nocase: true, dot: true, basename: !whole })
        return { length: pattern.length, match: (address, path) => whole ? test(address) : path !== undefined && test(path) }
      }),
    }
    this.registrations.set(id, registration)
    this.refresh()
    return () => {
      if (this.registrations.get(id) !== registration) return
      this.registrations.delete(id)
      this.refresh()
    }
  }

  explicitTab(kind: string): ExplicitTab | undefined {
    return this.active.has(kind) ? undefined : this.lookupExplicitTab?.(kind)
  }

  get(kind: string): SidebarRightTabDefinition | undefined {
    const native = this.active.get(kind)
    if (native !== undefined) return native.definition
    const explicit = this.explicitTab(kind)
    return explicit?.enabled === true ? explicit.definition : undefined
  }
  entries(): readonly SidebarRightTabDefinition[] { return this.definitions }
  guide(): readonly SidebarRightGuideBox[] { return this.guideBoxes }

  candidates(address: string): readonly SidebarRightTabDefinition[] {
    const path = uriPath(address)
    return [...this.active.values()].flatMap(({ definition, band, matchers }) => {
      const length = Math.max(-1, ...matchers.filter(entry => entry.match(address, path)).map(entry => entry.length))
      return length < 0 || definition.canOpen?.(address) === false ? [] : [{ definition, band, length }]
    }).sort((a, b) => ranks[b.band] - ranks[a.band] || b.length - a.length).map(entry => entry.definition)
  }

  claim(address: string, kind?: string): SidebarRightTabClaim {
    const definition = kind === undefined ? this.candidates(address)[0] : this.get(kind)
    if (definition === undefined) {
      throw new Error(kind === undefined
        ? `sidebarRight: no registered tab type claims "${address}"`
        : `sidebarRight: no tab type is registered as "${kind}"`)
    }
    if (kind !== undefined && definition.canOpen?.(address) === false) {
      throw new Error(`sidebarRight: tab type "${kind}" refuses "${address}"`)
    }
    return { kind: definition.kind, contentId: address, title: definition.title(address) }
  }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener)
    const offExplicit = this.subscribeExplicitTabs?.(listener)
    return () => { this.listeners.delete(listener); offExplicit?.() }
  }

  private refresh(): void {
    const active = new Map<string, Registration>()
    for (const entry of this.registrations.values()) {
      const winner = active.get(entry.definition.kind)
      if (winner === undefined || ranks[entry.band] > ranks[winner.band]) active.set(entry.definition.kind, entry)
    }
    this.active = new Map([...this.registrations.values()]
      .filter(entry => active.get(entry.definition.kind) === entry)
      .map(entry => [entry.definition.kind, entry]))
    this.definitions = [...this.active.values()].map(entry => entry.definition)
    this.guideBoxes = this.definitions.flatMap(({ kind, id, guide = [] }) =>
      guide.map(entry => ({ ...entry, kind, providerId: id }))).sort((a, b) => a.order - b.order)
    notifySubscribers(this.listeners, '[dsh-better-sidebar] sidebarRightTabs')
  }
}
