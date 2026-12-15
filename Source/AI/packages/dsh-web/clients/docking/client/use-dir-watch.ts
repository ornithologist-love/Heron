import { useCallback, useEffect, useState, useMemo, useRef, useSyncExternalStore } from 'react'
import { FS_TREES_MAX_PATHS } from '../fs-batch.ts'
import { api, type FsLevel } from './api.ts'
import { usePolling } from './use-polling.ts'

export interface DirectoryWatchOptions {
  sessionId: string | undefined
  root: string | undefined
  dirs: readonly string[]
  visible?: boolean
  onStale: (dirs: readonly string[]) => void
}

function subscribeVisibility(notify: () => void): () => void {
  document.addEventListener('visibilitychange', notify)
  return () => document.removeEventListener('visibilitychange', notify)
}
const pageVisible = (): boolean => document.visibilityState !== 'hidden'

// A tree may remember descendants of a collapsed directory. Watch only the
// visible branches, with the same one-batch budget as the original watcher.
function visiblePaths(root: string, dirs: readonly string[]): string[] {
  const paths = new Set([root])
  for (const dir of [...dirs].sort((a, b) => a.length - b.length)) {
    if (paths.size === FS_TREES_MAX_PATHS) break
    const slash = Math.max(dir.lastIndexOf('/'), dir.lastIndexOf('\\'))
    if (slash > 0 && paths.has(dir.slice(0, slash))) paths.add(dir)
  }
  return [...paths]
}

// The explorer displays names and attributes. File contents and editor
// versions are handled independently from directory membership.
function signature(level: FsLevel): string {
  return JSON.stringify([level.error, level.truncated, level.entries.map(entry =>
    [entry.name, entry.isDir, entry.hidden, entry.compact, entry.isSymlink, entry.broken])])
}

/** Subscribe to visible levels. Fall back to batch polling on disconnect. */
export function useDirectoryWatch({ sessionId, root, dirs, visible = true, onStale }: DirectoryWatchOptions): void {
  const active = useSyncExternalStore(subscribeVisibility, pageVisible, () => false)
  const armed = visible && active && !!sessionId && !!root
  const key = dirs.join('\0')
  const paths = useMemo(() => root ? visiblePaths(root, key ? key.split('\0') : []) : [], [root, key])
  const previous = useRef(new Map<string, string>())
  const stale = useRef(onStale)
  stale.current = onStale

  const refresh = useCallback(async (signal: AbortSignal) => {
    if (!sessionId || !root) return
    const { levels } = await api.fsTrees({ sessionId, cwd: root }, paths, undefined, signal)
    if (signal.aborted) return
    const changed: string[] = []
    const next = new Map<string, string>()
    for (const level of levels) {
      const current = signature(level)
      next.set(level.path, current)
      const before = previous.current.get(level.path)
      if (before !== undefined && before !== current) changed.push(level.path)
    }
    previous.current = next
    if (changed.length) stale.current(changed)
  }, [sessionId, root, paths])

  const [fallback, setFallback] = useState(false)
  useEffect(() => {
    if (!armed || !sessionId) return
    const controller = new AbortController()
    const { signal } = controller
    setFallback(false)
    async function follow(id: string) {
      try {
        for await (const frame of api.directoryChanges(id, paths, signal)) {
          if (signal.aborted) return
          stale.current(frame.paths)
        }
      } catch {
        // The authenticated batch reader remains available on hosts without a watcher.
      }
      if (!signal.aborted) {
        previous.current.clear()
        stale.current(paths)
        setFallback(true)
      }
    }
    void follow(sessionId)
    return () => controller.abort()
  }, [armed, sessionId, paths])
  usePolling(armed && fallback, refresh, { intervalMs: 2500, mode: 'self-scheduling', immediate: true })
}
