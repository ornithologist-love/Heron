/**
 * The running Agent mode a Session records (`solo` / `orchestrated`), read from
 * the Host-backed `agentPreset` projection the native session header already
 * labels. The desktop workbench replaces that header with its own tab strip, so
 * this factory-free helper gives the strip the same two words.
 */

/** The two runtime modes the Host publishes as a session's `agentPreset`. */
export type RuntimeMode = 'solo' | 'orchestrated'

type ModeValues = { readonly agentPreset?: unknown; readonly runningAgentPreset?: unknown }

/** Structural slice of the session-list feed this reader touches. */
export interface RuntimeModeFeed {
  byId?: Readonly<Record<string, {
    projectionValues?: ModeValues
  } | undefined>>
  projectionsBySession?: Readonly<Record<string, {
    values?: ModeValues
  } | undefined>>
}

/**
 * Narrow one projected value to a runtime mode.
 * @param value - the projected `agentPreset` value.
 * @returns the mode, or undefined for another preset or an absent value.
 */
export function runtimeModeOf(value: unknown): RuntimeMode | undefined {
  return value === 'solo' || value === 'orchestrated' ? value : undefined
}

/**
 * Resolve one session's runtime mode from the list feed.
 *
 * The summary projection wins (it is what the native header label reads); the
 * per-session projection store is the fallback for a list that has not folded
 * the summary yet.
 * @param feed - the session list snapshot.
 * @param sessionId - the session whose mode is displayed, if any.
 * @returns the mode, or undefined when the deployment publishes none.
 */
export function sessionRuntimeMode(
  feed: RuntimeModeFeed | undefined,
  sessionId: string | undefined,
  field: keyof ModeValues = 'agentPreset',
): RuntimeMode | undefined {
  if (feed === undefined || sessionId === undefined) return undefined
  return runtimeModeOf(feed.byId?.[sessionId]?.projectionValues?.[field])
    ?? runtimeModeOf(feed.projectionsBySession?.[sessionId]?.values?.[field])
}
