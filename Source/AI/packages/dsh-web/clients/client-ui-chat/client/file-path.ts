/** Gesture-time path resolution for Chat-owned file references. */
import type { Context } from '@deepseek-ai/cordis'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import { resolveWorkspacePath } from '@deepseek-ai/dsh-util-workspace-path'
import type {} from '@deepseek-ai/dsh-api-session-controller/client'

/** Only supported image formats may reach the inline image renderer. */
export function imageMediaType(path: string): string | undefined {
  const extension = /\.(png|jpe?g|webp|gif|bmp|ico|avif|svg)$/i.exec(path)?.[1]?.toLowerCase()
  if (extension === undefined) return undefined
  if (extension === 'jpg') return 'image/jpeg'
  if (extension === 'ico') return 'image/x-icon'
  if (extension === 'svg') return 'image/svg+xml'
  return `image/${extension}`
}

/**
 * Bind path resolution to the originating Session without capturing its current directory.
 * @param ctx - Chat plugin context.
 * @param sessionId - Original Session identity.
 * @returns Resolver using the live working directory, falling back to the workspace root.
 */
export function sessionFilePath(ctx: Context, sessionId: SessionId): (path: string) => string {
  return (path) => {
    const cwd = ctx.sessions.list.getSnapshot().byId[sessionId]?.cwd
    const current = ctx.sessions.binding(sessionId)?.session.projections.faceOf('workingDirectory').getSnapshot() as string | null | undefined
    return resolveWorkspacePath(current ?? cwd, path)
  }
}
