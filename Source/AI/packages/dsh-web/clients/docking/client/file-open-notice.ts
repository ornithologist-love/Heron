import { createElement, useSyncExternalStore } from 'react'
import { createSnapshotStore, type ObservableSnapshot } from '@deepseek-ai/dsh-client-store'
import { IconWarningOutlineRegular, Toast } from '@deepseek-ai/dsh-client-ui-primitives'
import type { Context } from '../context-types.ts'

interface Notice {
  readonly sequence: number
  readonly message: string
}

function FileOpenToast({ notices, dismiss }: {
  notices: ObservableSnapshot<Notice | null>
  dismiss: (notice: Notice) => void
}) {
  const notice = useSyncExternalStore(notices.subscribe, notices.getSnapshot, notices.getSnapshot)
  if (notice === null) return null
  return createElement(Toast, {
    key: notice.sequence,
    text: notice.message,
    icon: createElement(IconWarningOutlineRegular),
    onDone: () => { dismiss(notice) },
  })
}

/** Keep one native shell toast for file-open failures. */
export function registerFileOpenNotice(ctx: Context): (message: string) => void {
  const notices = createSnapshotStore<Notice | null>(null)
  let sequence = 0
  let active = false
  const dismiss = (notice: Notice): void => {
    if (notices.getSnapshot() === notice) notices.set(null)
  }
  ctx.effect(() => {
    const unregister = ctx.slots.inject('shell.overlay', () => ctx.slots.register({
      name: 'shell.overlay',
      id: 'better-sidebar.file-open-notice',
      registrant: 'dsh-better-sidebar',
      inject: () => ({ notices, dismiss }),
    }, FileOpenToast))
    active = true
    return () => {
      active = false
      unregister()
      notices.set(null)
    }
  }, 'dsh-better-sidebar: file-open notice')

  return (message) => {
    if (!active || notices.getSnapshot()?.message === message) return
    notices.set({ sequence: ++sequence, message })
  }
}
