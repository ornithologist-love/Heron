import type { SessionScope } from './api.ts'
import type { OpenTabSeed } from './service.ts'
import { isNativeDock } from '../../../bridge/view-mode.js'

const MAX = 4096

function clip(value: unknown): string | undefined {
  return typeof value === 'string' && value.length > 0 && value.length <= MAX ? value : undefined
}

/** Forward a conversation-side tab open to the native desktop dock. */
export function postNativeDockOpen(seed: OpenTabSeed, scope?: SessionScope): boolean {
  if (!isNativeDock()) return false
  const type = clip(seed.type)
  if (type === undefined) return false
  const payload = {
    event: 'heron-ai-dock-open',
    type,
    title: clip(seed.title),
    path: clip(seed.path),
    url: clip(seed.url),
    id: clip(seed.id),
    sessionId: clip(scope?.sessionId),
    line: typeof seed.line === 'number' && Number.isInteger(seed.line) && seed.line > 0 ? seed.line : undefined,
  }
  window.chrome?.webview?.postMessage(JSON.stringify(payload))
  return true
}
