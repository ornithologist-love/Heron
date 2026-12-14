/**
 * Temp-tree removal for specs that spawn real child processes or hold OS
 * handles (zip / tar / git / fd / rg / powershell / `fs.watch`) inside the
 * tree they are about to delete.
 *
 * `rmSync(path, { recursive: true, force: true })` is not enough on Windows:
 * a child that was just killed, or a watcher that was just closed, can still
 * hold a handle for a few milliseconds, and the removal then fails with
 * ENOTEMPTY / EBUSY / EPERM **from the cleanup of a test that had already
 * passed** — which is how the Windows lane went red on 2026-10-15
 * (`tests/archive.spec.ts`'s afterEach, `ENOTEMPTY: rmdir …archives-pvpAWR`,
 * on a run where only that cleanup failed and 2466 tests passed).
 *
 * `maxRetries` + `retryDelay` is Node's own remedy for exactly this, so every
 * risky cleanup goes through here instead of repeating the retry inline.
 * The same archive cleanup flaked again on 2026-10-28 under a loaded runner,
 * so the budget now covers a slower handle release than the original 10×50 ms;
 * the Windows lane still hit it once on 2026-10-29, hence the 6 s budget.
 * POSIX runs are unaffected: the first attempt succeeds and no retry happens.
 */
import { mkdtempSync, rmSync, symlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'

/**
 * Remove one file or directory tree, retrying while a just-closed handle is
 * still being released by the OS.
 * @param path - file or directory to remove (missing paths are ignored).
 */
export function removeTree(path: string): void {
  rmSync(path, { recursive: true, force: true, maxRetries: 60, retryDelay: 100 })
}

export const directoryLinkType = process.platform === 'win32' ? 'junction' : 'dir'

/** Windows may deny file symlinks for this process. The file-link specs report that as a skip. */
export function supportsFileSymlinks(): boolean {
  if (process.platform !== 'win32') return true
  const dir = mkdtempSync(join(tmpdir(), 'docking-file-link-'))
  try {
    const target = join(dir, 'target.txt')
    writeFileSync(target, '')
    try {
      symlinkSync(target, join(dir, 'alias.txt'), 'file')
      return true
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === 'EPERM') return false
      throw error
    }
  } finally {
    removeTree(dir)
  }
}
