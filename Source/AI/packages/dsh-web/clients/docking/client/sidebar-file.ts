/**
 * Opening one workspace file in the sidebar's own editor.
 *
 * Resolves a relative path against the caller's live workspace root (`options.cwd`
 * from `useSessionRoot`) and falls back to the session list's stored cwd, then
 * routes directly through `betterSidebar.openTab({ type: 'editor', ... })`.
 */
import type { Context } from '../context-types.ts'
import { resolveAddressPath } from './address-base.ts'

export function openSidebarFile(
  ctx: Context,
  sessionId: string,
  path: string,
  options: { line?: number; cwd?: string } = {},
): void {
  const summary = ctx.sessions?.list?.getSnapshot?.()?.byId?.[sessionId]
  const cwd = options.cwd ?? summary?.cwd
  const absolute = resolveAddressPath(cwd, path)
  const at = Math.max(absolute.lastIndexOf('/'), absolute.lastIndexOf('\\'))
  const title = at === -1 ? absolute : absolute.slice(at + 1)
  ctx.get('betterSidebar')?.openTab({
    type: 'editor',
    title,
    path: absolute,
    id: `editor:${absolute}`,
    ...(options.line === undefined ? {} : { line: options.line }),
  }, { sessionId, cwd })
}
