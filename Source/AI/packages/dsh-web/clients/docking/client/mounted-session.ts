/**
 * Observation of which conversation's seat is currently mounted on screen.
 *
 * Reads `ctx.get('sidebarRight')?.mounted` (DSH 0.1.7+ `ISidebarRight.mounted`)
 * when available, and falls back to the session-list subscription pulse so a
 * late service or a test mock with `sessions.list.getSnapshot().current` still
 * resolves cleanly.
 */
import type { Context } from '../context-types.ts'

export interface MountedSessions {
  getSnapshot(): string | undefined
  subscribe(listener: () => void): () => void
}

interface MountedFace {
  mounted?: MountedSessions
}

function controllerOf(ctx: Context): MountedFace | undefined {
  try {
    return ctx.get('sidebarRight') as unknown as MountedFace | undefined
  } catch {
    return undefined
  }
}

function fallbackSessionIdOf(ctx: Context): string | undefined {
  try {
    const snap = ctx.sessions?.list?.getSnapshot?.() as { current?: unknown; byId?: Record<string, unknown> } | undefined
    if (typeof snap?.current === 'string' && snap.current !== '') return snap.current
    return undefined
  } catch {
    return undefined
  }
}

/**
 * The observable face of the mounted conversation's session id.
 */
export function mountedSessions(ctx: Context): MountedSessions {
  return {
    getSnapshot: () => {
      try {
        const mounted = controllerOf(ctx)?.mounted
        if (typeof mounted?.getSnapshot === 'function') {
          const id = mounted.getSnapshot()
          if (id !== undefined) return id
        }
        return fallbackSessionIdOf(ctx)
      } catch {
        return fallbackSessionIdOf(ctx)
      }
    },
    subscribe: (listener) => {
      const mounted = controllerOf(ctx)?.mounted
      return typeof mounted?.subscribe === 'function'
        ? mounted.subscribe(listener)
        : (ctx.sessions?.list?.subscribe?.(listener) ?? (() => {}))
    },
  }
}

/**
 * The session id currently mounted on screen, or `undefined` when none is.
 */
export function mountedSessionId(ctx: Context): string | undefined {
  return mountedSessions(ctx).getSnapshot()
}
