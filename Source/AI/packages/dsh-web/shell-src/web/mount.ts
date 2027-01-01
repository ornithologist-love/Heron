/**
 * Application mount through a dependency fiber, so replacing `uiRenderer`
 * remounts the application. Shared by `AppWebEntry` and the test carrier.
 * @module @deepseek-ai/dsh-client-web/src/mount
 */
import type { Context } from '@deepseek-ai/cordis'
import type {} from '@deepseek-ai/dsh-client-ui-renderer/client'
import type { bindSharedViews } from './shared-views.ts'

declare module '@deepseek-ai/cordis' {
  interface Events {
    /** @mode serial */
    'web/reload-views'(revision: string): Promise<boolean>
  }
}

/**
 * Mount the UI renderer into `container` through a dependency fiber on
 * `uiRenderer`: the mount effect installs when the service is provided and
 * reinstalls when it is replaced.
 * @param ctx - booted root Context.
 * @param container - application mount point.
 * @returns resolves once the dependency fiber exists; with `uiRenderer`
 * already provided (as after `bootClient`) the mount effect is installed by
 * then, otherwise it installs when the service arrives.
 */
export async function mountClient(ctx: Context, container: HTMLElement, loadViews?: ReturnType<typeof bindSharedViews>): Promise<void> {
  const mounted = ctx.inject(['uiRenderer', 'modules'], (scope) => {
    scope.effect(() => {
      // Cordis unloads dependent slot adapters asynchronously. Never render a partially torn-down tree.
      const state = scope.modules.entries.state
      let unmount: (() => void) | undefined
      const sync = () => {
        if (state.getSnapshot().replacingServices) {
          unmount?.()
          unmount = undefined
        } else {
          unmount ??= scope.uiRenderer.mount(container)
        }
      }
      sync()
      const unsubscribe = state.subscribe(sync)
      const off = scope.on('web/reload-views', async revision => {
        if (!unmount || !loadViews) return false
        const apply = await loadViews(revision)
        if (!unmount) return false
        unmount()
        unmount = undefined
        apply(sync)
        return true
      })
      return () => { off(); unsubscribe(); unmount?.(); unmount = undefined }
    }, 'web boot: application mount')
  })
  await mounted
}
