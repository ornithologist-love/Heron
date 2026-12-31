import type { MarkdownFileMentions } from '@deepseek-ai/dsh-client-ui-primitives'
import type { HTMLAttributes } from 'react'
import type { Context } from '../context-types.ts'
import { t } from './locales.ts'

/** The gesture props the host attaches to one resolved file mention. */
type FileMentionTriggerProps = Pick<HTMLAttributes<HTMLElement>, 'onContextMenu' | 'onKeyDown' | 'tabIndex'>

/**
 * The optional Host provider consumed by Chat. DSH 0.2.2 added the third
 * argument; it carries the ordinary file gesture binding (the file context
 * menu), so a wrapper MUST forward it to the stock provider even when it only
 * wants to add matches.
 */
interface ChatFileMentions {
  forClosing(
    owner: { openFile: (path: string) => void },
    sessionId: string,
    getFileTriggerProps?: (path: string) => FileMentionTriggerProps,
  ): MarkdownFileMentions | undefined
}

/** Use the session's working directory to identify absolute Markdown paths and reject POSIX paths the host would rewrite. */
export function isAbsoluteMarkdownPath(value: string, cwd?: string): boolean {
  if (!/\.(?:md|markdown)$/i.test(value) || /[\s\p{Cc}]/u.test(value)) return false
  const windowsWorkspace = cwd !== undefined && (/^[A-Za-z]:[\\/]/.test(cwd)
    || /^\\\\[^\\/]+[\\/][^\\/]+(?:[\\/]|$)/.test(cwd))
  if (value.startsWith('/')) return windowsWorkspace || !value.includes('\\')
  return windowsWorkspace && (/^[A-Za-z]:[\\/]/.test(value) || /^\\\\[^\\/]+[\\/][^\\/]+[\\/]/.test(value))
}

/** Resolve the host gesture binding without letting a host refusal break the click path. */
function triggerPropsOf(
  getFileTriggerProps: ((path: string) => FileMentionTriggerProps) | undefined,
  path: string,
): FileMentionTriggerProps | undefined {
  if (getFileTriggerProps === undefined) return undefined
  try {
    return getFileTriggerProps(path)
  } catch {
    return undefined
  }
}

/** Append absolute Markdown path entries after the host's file claim results. */
export function markdownMentionsFor(
  owner: { openFile: (path: string) => void },
  stock: MarkdownFileMentions | undefined,
  cwd?: string,
  isActive: () => boolean = () => true,
  getFileTriggerProps?: (path: string) => FileMentionTriggerProps,
): MarkdownFileMentions {
  return {
    resolve(value) {
      const existing = stock?.resolve(value)
      if (existing !== undefined) return existing
      if (!isAbsoluteMarkdownPath(value, cwd)) return undefined
      const contextMenuProps = triggerPropsOf(getFileTriggerProps, value)
      return {
        open: () => { if (isActive()) owner.openFile(value) },
        label: t('openFileSide') + ': ' + value,
        title: value,
        ...(contextMenuProps === undefined ? {} : { contextMenuProps }),
      }
    },
  }
}

/** Register chat Markdown paths for the host service's lifetime and stop extending claim results after disposal. */
export function registerChatMarkdownMentions(ctx: Context): () => Promise<void> {
  const seat = ctx.inject(['chatFileMentions'], injected => {
    const service = injected.get('chatFileMentions') as ChatFileMentions
    const original = service.forClosing
    let active = true
    const wrapped: ChatFileMentions['forClosing'] = (owner, sessionId, getFileTriggerProps) => {
      // Forward the third argument even when this extension is inactive:
      // dropping it would strip the host's own file context menu.
      const stock = original.call(service, owner, sessionId, getFileTriggerProps)
      if (!active) return stock
      const cwd = ctx.sessions.list.getSnapshot().byId[sessionId]?.cwd
      return markdownMentionsFor(owner, stock, cwd, () => active, getFileTriggerProps)
    }
    service.forClosing = wrapped
    return () => {
      active = false
      if (service.forClosing === wrapped) service.forClosing = original
    }
  })
  return () => seat.dispose()
}
