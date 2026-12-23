/** Original-file menu contributions owned by the file-action capability. */
import type { Context } from '@deepseek-ai/cordis'
import type { MenuAction } from '@deepseek-ai/dsh-client-ui-context-menu/client'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { FileActions, FileActionSource } from '../types.ts'
import { writeClipboard } from '@deepseek-ai/dsh-client-ui-primitives'
import { fileMediaUrl, pathPartsOf } from '@deepseek-ai/dsh-util-workspace-path'
import mime from 'mime'
import type { FileActionKey } from './locales.ts'

/** Managed operations scoped to the Session that supplied the path. */
export interface WorkspaceFileActions {
  readonly remoteWorkspace: boolean
  canReveal(): boolean
  stat(sessionId: SessionId, path: string, signal: AbortSignal): Promise<string | undefined>
  download(sessionId: SessionId, path: string, signal: AbortSignal): Promise<Blob>
  preview(sessionId: SessionId, path: string, signal: AbortSignal): Promise<Uint8Array<ArrayBuffer>>
  reveal(sessionId: SessionId, path: string, signal: AbortSignal): Promise<void>
}

/**
 * Register original-byte operations without requiring an application-opening plugin.
 * @param ctx - menu and authorized file-read services.
 * @param actions - file-action owner.
 * @param t - localized labels and feedback.
 */
export function registerFileMenus(ctx: Context, actions: FileActions, t: (key: FileActionKey) => string): void {
  const lifetime = new AbortController()
  ctx.effect(() => () => { lifetime.abort() }, 'file actions: feedback lifetime')
  const workspace = ctx.workspaceFileActions
  const revealLabel = () => t(document.documentElement.dataset.platform === 'darwin' ? 'menu.finder' : 'menu.reveal')
  const read = (sessionId: SessionId, path: string, mediaType: string) => async (signal: AbortSignal): Promise<Blob> => {
    const blob = await workspace.download(sessionId, path, signal)
    return mediaType === '' ? blob : blob.slice(0, blob.size, mediaType)
  }
  const fileInfo = async (sessionId: SessionId, path: string, signal: AbortSignal) => {
    let absolutePath: string | undefined
    if (!workspace.remoteWorkspace) {
      try {
        // Leave time to render the original path even if the stat does not respond.
        absolutePath = await workspace.stat(sessionId, path, AbortSignal.any([signal, AbortSignal.timeout(650)]))
      } catch (_error) {
        // The path from the transcript remains displayable and copyable.
      }
    }
    signal.throwIfAborted()
    return { absolutePath }
  }
  const pathActions = (sessionId: SessionId, path: string, absolutePath: string | undefined): MenuAction[] => {
    const displayPath = absolutePath ?? path
    return [
      { id: 'path', label: t(workspace.remoteWorkspace ? 'path.remote' : absolutePath === undefined ? 'path.reference' : 'path.file'),
        headingValue: displayPath },
      { id: 'copyPath', icon: { key: 'file-actions.copy' }, label: t('path.copy'), failureLabel: t('menu.copyFailed'),
        run: async () => {
          lifetime.signal.throwIfAborted()
          if (!await writeClipboard(displayPath)) throw new Error('Clipboard unavailable')
          ctx.contextMenus.notify(t('menu.copied'), true)
        } },
      ...(absolutePath !== undefined && !workspace.remoteWorkspace && workspace.canReveal() ? [{
        id: 'revealPath', icon: { key: 'file-actions.reveal' }, label: revealLabel(), failureLabel: t('path.revealError'),
        run: () => workspace.reveal(sessionId, absolutePath, lifetime.signal),
      }] : []),
    ]
  }
  const save = async (source: FileActionSource, mode: 'download' | 'saveAs'): Promise<void> => {
    const result = await actions.save(source, mode)
    lifetime.signal.throwIfAborted()
    if (result.status === 'cancelled') return
    ctx.contextMenus.notify(
      t(result.status === 'requested' ? 'menu.downloadStarted' : mode === 'download' ? 'menu.downloaded' : 'menu.saved'),
      true,
    )
  }
  const copy = async (source: FileActionSource): Promise<void> => {
    await actions.copyImage(source)
    ctx.contextMenus.notify(t('menu.copied'), true)
  }
  ctx.effect(() => ctx.contextMenus.register({
    id: 'file-actions.file', target: 'file', order: 200,
    resolve: async ({ sessionId, path }, signal) => {
      const { absolutePath } = await fileInfo(sessionId, path, signal)
      const available = absolutePath !== undefined
      const disabledReason = available ? undefined : t(workspace.remoteWorkspace ? 'path.remoteUnavailable' : 'path.unavailable')
      const mediaType = mime.getType(path) ?? ''
      const source: FileActionSource = {
        url: fileMediaUrl(document.baseURI, absolutePath ?? path) ?? path,
        name: pathPartsOf(path).name,
        mediaType,
        read: read(sessionId, path, mediaType),
      }
      const image = mediaType.startsWith('image/')
      return [
        ...pathActions(sessionId, path, absolutePath),
        ...(image ? [{ id: 'copyImage', icon: { key: 'file-actions.copy' }, separatorBefore: true,
          failureLabel: t('menu.copyFailed'), label: t('menu.copyImage'), disabled: !available, disabledReason,
          run: () => copy(source) }] : []),
        { id: 'download', icon: { key: 'file-actions.download' }, failureLabel: t('menu.saveFailed'),
          label: t('menu.download'), separatorBefore: !image, disabled: !available, disabledReason, run: () => save(source, 'download') },
        ...(actions.canSaveAs ? [{
          id: 'saveAs', icon: { key: 'file-actions.save' }, failureLabel: t('menu.saveFailed'), label: t('menu.saveAs'),
          disabled: !available, disabledReason, run: () => save(source, 'saveAs'),
        }] : []),
      ]
    },
  }), 'file actions: file menu')
  ctx.effect(() => ctx.contextMenus.register({
    id: 'file-actions.image', target: 'image', order: 100,
    resolve: async (target, signal) => {
      const { sessionId, path } = target
      const workspaceImage = sessionId !== undefined && path !== undefined
      const absolutePath = workspaceImage ? (await fileInfo(sessionId, path, signal)).absolutePath : undefined
      const name = target.name ?? (path === undefined ? undefined : pathPartsOf(path).name)
      const mediaType = target.mediaType || mime.getType(name ?? target.url) || undefined
      const source: FileActionSource = {
        ...target,
        ...(name === undefined ? {} : { name }),
        ...(mediaType === undefined ? {} : { mediaType }),
        ...(workspaceImage ? { read: read(sessionId, path, mediaType ?? '') } : {}),
      }
      const disabled = workspaceImage && absolutePath === undefined
      const disabledReason = disabled ? t(workspace.remoteWorkspace ? 'path.remoteUnavailable' : 'path.unavailable') : undefined
      return [
        ...(workspaceImage ? pathActions(sessionId, path, absolutePath) : []),
        { id: 'copy', icon: { key: 'file-actions.copy' }, failureLabel: t('menu.copyFailed'), label: t('menu.copyImage'),
          separatorBefore: workspaceImage, disabled, disabledReason, run: () => copy(source) },
        { id: 'download', icon: { key: 'file-actions.download' }, failureLabel: t('menu.saveFailed'), label: t('menu.download'),
          disabled, disabledReason, run: () => save(source, 'download') },
        ...(actions.canSaveAs ? [{
          id: 'saveAs', icon: { key: 'file-actions.save' }, failureLabel: t('menu.saveFailed'), label: t('menu.saveAs'),
          disabled, disabledReason, run: () => save(source, 'saveAs'),
        }] : []),
      ]
    },
  }), 'file actions: image menu')
}
