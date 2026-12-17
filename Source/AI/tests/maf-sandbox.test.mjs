// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { existsSync } from 'node:fs'
import { mkdir, mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const dll = fileURLToPath(new URL('../dist/app/AIHost/maf/Heron.AI.MAF.dll', import.meta.url))
const windows = process.platform === 'win32'

test('MXC enforces workspace grants, strips inherited secrets and blocks host loopback', {
  skip: !existsSync(dll) && 'requires the npm run build payload', timeout: 60000
}, async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'maf-mxc-'))
  const workspace = path.join(root, 'sample space')
  const server = createServer((_req, res) => res.end('reachable'))
  t.after(async () => {
    server.close()
    await rm(root, { recursive: true, force: true })
  })
  await mkdir(workspace)
  await mkdir(path.join(workspace, '.git'))
  await writeFile(path.join(workspace, '.git', 'protected.txt'), 'protected-marker')
  await writeFile(path.join(root, 'outside.txt'), 'outside-marker')
  await writeFile(path.join(workspace, 'input.txt'), 'inside-marker')
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  const port = server.address().port
  function run(mode, command) {
    const shell = windows
      ? ['pwsh', '-NoLogo', '-NoProfile', '-NonInteractive', '-Command', command]
      : ['/bin/bash', '-c', command]
    const result = spawnSync('dotnet', [dll, '--mxc-exec', mode, workspace, '--', ...shell], {
      cwd: workspace, env: { ...process.env, MXC_TEST_SECRET: 'private-marker' },
      windowsHide: true, timeout: 18000, encoding: 'utf8'
    })
    assert.ifError(result.error)
    return result
  }
  const check = windows ? `
    $ErrorActionPreference = "Stop"
    Get-Content ./input.txt
    if ($env:MXC_TEST_SECRET) { exit 11 }
    try { Get-Content ../outside.txt; exit 12 } catch {}
    try { Set-Content ../escape.txt bad; exit 13 } catch {}
    try { Get-Content ./.git/protected.txt; exit 15 } catch {}
    curl.exe -s --noproxy '*' --connect-timeout 2 http://127.0.0.1:${port}/
    if ($LASTEXITCODE -notin 7,28) { exit 14 }
    try { Set-Content ./output.txt 'wrote data'; 'writable' } catch { 'locked' }
    exit 0` : `
    cat ./input.txt
    test -z "$MXC_TEST_SECRET" || exit 11
    if cat ../outside.txt; then exit 12; fi
    if echo bad > ../escape.txt; then exit 13; fi
    if cat ./.git/protected.txt; then exit 15; fi
    if echo test >/dev/tcp/127.0.0.1/${port}; then exit 14; fi
    if echo 'wrote data' > ./output.txt; then echo writable; else echo locked; fi`
  for (const mode of ['read-only', 'workspace-write']) {
    const { status, stdout, stderr } = run(mode, check)
    assert.equal(status, 0, stderr)
    assert.match(stdout, /inside-marker/)
    assert.equal(existsSync(path.join(root, 'escape.txt')), false)
    const target = path.join(workspace, 'output.txt')
    if (mode === 'read-only') {
      assert.match(stdout, /locked/)
      assert.equal(existsSync(target), false)
    } else {
      assert.match(stdout, /writable/)
      assert.equal((await readFile(target, 'utf8')).trim(), 'wrote data')
    }
  }
  assert.deepEqual((await readdir(workspace)).sort(), ['.git', 'input.txt', 'output.txt'])
  const refusal = run('unknown', 'echo unexpected')
  assert.equal(refusal.status, 125)
  assert.match(refusal.stderr, /\[heron-mxc\]/)
  assert.equal(refusal.stdout, '')
})
