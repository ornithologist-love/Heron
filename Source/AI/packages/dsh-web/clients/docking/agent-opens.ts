import type { HostTabOpen } from './host-tab-contract.ts'

/** What the model asked to open. */
export type AgentOpenKind = 'file' | 'folder' | 'url'

/** One pending/broadcast open request (the wire face over the push socket). */
interface AgentOpenEnvelope {
  /** Opaque id (host-generated; the client ignores it beyond dedupe/debug). */
  id: string
  /** The session whose sidebar the open is targeted at. */
  sessionId: string
}

interface ResourceOpen {
  kind: AgentOpenKind
  /** Absolute local path (file/folder) or http(s) URL. */
  target: string
  /** Tab title the client should use (basename / hostname / caller-supplied). */
  title: string
  /** Host plugin requests do not depend on the built-in sidebar_open setting. */
  source?: 'plugin'
}

type OpenIntent = ResourceOpen | { kind: 'tab'; tab: HostTabOpen }
export type AgentOpenRequest = AgentOpenEnvelope & OpenIntent
