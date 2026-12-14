/**
 * The worktree family of path bugs: #947 (a chat link into a worktree doubled
 * its path into an ENOENT) and #950 (the same relative path resolving to two
 * different checkouts, silently).
 *
 * Both come from ONE rule the plugin broke: a session-scoped file ADDRESS
 * (`dsh-resource://file/session/<sid>/<path>`) is built and read against the
 * session's stored header cwd — the host does it that way on both ends — while
 * the plugin's own filesystem routes follow the ACTIVE git worktree (#802).
 * A relative path in an address, re-resolved by a worktree-rooted reader,
 * therefore lands on `<worktree>/<the path the header cwd was stripped from>`
 * (ENOENT) or on the same-named file of another checkout (silent).
 *
 * The fix this spec pins: the address's base is the stored cwd, and the
 * address's path becomes ABSOLUTE at the boundary where the address is read,
 * so no worktree-rooted code downstream can re-base it.
 */
import { describe, expect, it } from 'vitest'
import { spawnSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { addressBaseOf, resolveAddressPath } from '../src/client/address-base.ts'
import { resolveSidebarPath } from '../src/client/paths.ts'
import { fileAddressFor, parseFileAddress } from '../src/client/resource-address.ts'
import { openSidebarFile } from '../src/client/sidebar-file.ts'
import type { Context } from '../src/context-types.ts'

const IDENTITY = {
  GIT_AUTHOR_NAME: 'worktree-address-test',
  GIT_AUTHOR_EMAIL: 'test@dsh.invalid',
  GIT_COMMITTER_NAME: 'worktree-address-test',
  GIT_COMMITTER_EMAIL: 'test@dsh.invalid',
}

function git(cwd: string, args: string[]): string {
  const result = spawnSync('git', ['-c', 'core.hooksPath=', '-C', cwd, ...args], {
    encoding: 'utf8',
    env: { ...process.env, ...IDENTITY },
  })
  if (result.status !== 0) throw new Error(result.stderr || `git ${args.join(' ')} failed`)
  return result.stdout
}

/** One scratch checkout pair: the main workspace and a worktree INSIDE it. */
interface Fixture {
  /** The session's stored header cwd (the main checkout). */
  readonly repo: string
  /** The linked worktree the agent actually works in, nested under `repo`. */
  readonly worktree: string
  readonly cleanup: () => void
}

/**
 * `git worktree add <repo>/frontend/.worktrees/wt` — the layout #947 was
 * reported against, and the one that makes an address's stripped prefix
 * collide with the worktree root.
 */
function makeFixture(): Fixture {
  const root = mkdtempSync(join(tmpdir(), 'dsh-worktree-address-'))
  const repoRaw = join(root, 'repo')
  const worktreeRaw = join(repoRaw, 'frontend', '.worktrees', 'wt')
  mkdirSync(join(repoRaw, 'src'), { recursive: true })
  // A same-named file in both checkouts: the silent half of the bug (#950).
  writeFileSync(join(repoRaw, 'src', 'a.ts'), 'main checkout\n')
  git(repoRaw, ['init', '-q'])
  git(repoRaw, ['checkout', '-q', '-b', 'main'])
  git(repoRaw, ['add', '-A'])
  git(repoRaw, ['commit', '-q', '-m', 'base'])
  mkdirSync(join(repoRaw, 'frontend', '.worktrees'), { recursive: true })
  git(repoRaw, ['worktree', 'add', '-q', '-b', 'agent', worktreeRaw])
  writeFileSync(join(worktreeRaw, 'src', 'a.ts'), 'worktree checkout\n')
  const repo = realpathSync.native(repoRaw)
  const worktree = realpathSync.native(worktreeRaw)
  return { repo, worktree, cleanup: () => rmSync(root, { recursive: true, force: true }) }
}

interface Harness {
  readonly ctx: Context
  /** Seeds handed to `ctx.betterSidebar.openTab`. */
  readonly opened: Record<string, unknown>[]
  /** Addresses handed to `ctx.sidebarRight.openResource`. */
  readonly resources: string[]
}

/**
 * A client context with one session at `cwd` plus the optional native faces.
 * @param cwd - the session list's stored header cwd.
 * @param claiming - whether a type other than this plugin's editor claims files.
 */
function makeCtx(cwd: string, claiming = false): Harness {
  const opened: Record<string, unknown>[] = []
  const resources: string[] = []
  const byId = { s1: { cwd } }
  const ctx = {
    // `subscribe` is what `createNativeSurface` keeps for its session pulse.
    sessions: { list: { getSnapshot: () => ({ byId }), subscribe: () => () => {} } },
    get: (name: string) => {
      if (name === 'sidebarRightTabs') {
        return claiming ? { candidates: () => [{ kind: 'drawio' }] } : { candidates: () => [{ kind: 'editor' }] }
      }
      if (name === 'sidebarRight') return { openResource: (address: string) => void resources.push(address) }
      if (name === 'betterSidebar') return { openTab: (seed: Record<string, unknown>) => void opened.push(seed) }
      return undefined
    },
  }
  return { ctx: ctx as unknown as Context, opened, resources }
}

describe('address base (worktree sessions)', () => {
  it('addressBaseOf answers the stored session cwd, or nothing it does not know', () => {
    const { ctx } = makeCtx('/repo')
    expect(addressBaseOf(ctx, 's1')).toBe('/repo')
    expect(addressBaseOf(ctx, 'unknown-session')).toBeUndefined()
    expect(addressBaseOf(ctx, undefined)).toBeUndefined()
    expect(addressBaseOf({} as never, 's1')).toBeUndefined()
  })

  it('resolves an address whose base is the header cwd into an absolute path (#947)', () => {
    const fixture = makeFixture()
    try {
      const absolute = join(fixture.worktree, 'src', 'a.ts')
      const address = `dsh-resource://file/session/s1/frontend/.worktrees/wt/src/a.ts`
      expect(fileAddressFor('s1', fixture.repo, absolute)).toBe(address)
      const parsed = parseFileAddress(address)!
      expect(parsed.path).toBe('frontend/.worktrees/wt/src/a.ts')

      const seededPath = resolveAddressPath(fixture.repo, parsed.path)
      expect(seededPath).toBe(absolute)
      expect(resolveSidebarPath(fixture.worktree, seededPath)).toBe(absolute)
      expect(existsSync(seededPath)).toBe(true)
      expect(existsSync(join(fixture.worktree, 'frontend', '.worktrees', 'wt', 'src', 'a.ts'))).toBe(false)
    } finally {
      fixture.cleanup()
    }
  })

  it('spells the resolved path in the base separator style (one spelling per file)', () => {
    expect(resolveAddressPath('C:\\repo', 'src/a.ts')).toBe('C:\\repo\\src\\a.ts')
    expect(resolveAddressPath('/repo', 'src/a.ts')).toBe('/repo/src/a.ts')
    expect(resolveAddressPath('C:\\repo', 'src\\a.ts')).toBe('C:\\repo\\src\\a.ts')
    expect(resolveAddressPath('/repo', 'src/a.ts')).toBe('/repo/src/a.ts')
    expect(resolveAddressPath('/repo', 'a\\b.ts')).toBe('/repo/a\\b.ts')
  })

  it('keeps a UNC prefix when folding separators (Windows + WSL workspace)', () => {
    const root = '\\\\wsl.localhost\\Ubuntu\\home\\me\\repo'
    const file = '\\\\wsl.localhost\\Ubuntu\\home\\me\\repo\\src\\a.ts'
    expect(resolveAddressPath(root, file)).toBe(file)
    expect(resolveAddressPath(root, 'src/a.ts')).toBe(file)
    expect(resolveAddressPath(root, '//wsl.localhost/Ubuntu/home/me/repo/src/a.ts')).toBe(file)
  })

  it('resolves a relative path against the live root, and the stored cwd only as a fallback (#950)', () => {
    const fixture = makeFixture()
    try {
      const live = makeCtx(fixture.repo)
      openSidebarFile(live.ctx, 's1', 'src/a.ts', { cwd: fixture.worktree })
      expect(live.opened[0]!.path).toBe(join(fixture.worktree, 'src', 'a.ts'))

      const fallback = makeCtx(fixture.repo)
      openSidebarFile(fallback.ctx, 's1', 'src/a.ts')
      expect(fallback.opened[0]!.path).toBe(join(fixture.repo, 'src', 'a.ts'))
    } finally {
      fixture.cleanup()
    }
  })
})
