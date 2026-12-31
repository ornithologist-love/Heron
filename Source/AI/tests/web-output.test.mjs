// Anchor: Docs/architecture/dsh-customization.md#source-and-build
import assert from 'node:assert/strict'
import { execFile } from 'node:child_process'
import { mkdir, mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { promisify } from 'node:util'

test('a Web-only build includes selected browser code without bundling the host or requiring MCP credentials', async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'heron-web-'))
  t.after(() => rm(root, { recursive: true, force: true }))
  const plugin = path.join(root, 'orchard')
  const output = path.join(root, 'output')
  const browser = path.join(plugin, 'trees')
  await mkdir(browser, { recursive: true })
  await writeFile(path.join(plugin, 'package.json'), JSON.stringify({
    name: 'orchard', heronAI: { managed: { web: ['trees'] }, content: { 'mcp-config.json': 'private.json' } }
  }))
  await writeFile(path.join(plugin, 'private.json'), JSON.stringify({
    mcpServers: { sensor: { url: 'https://sensor.invalid', bearerTokenEnv: 'ORCHARD_TEST_KEY' } }
  }))
  const id = 'orchard-trees'
  await writeFile(path.join(browser, 'package.json'), JSON.stringify({
    name: id, exports: { './client': './client.js' }, dsh: { client: { platform: 'web' } }
  }))
  const code = `window.__ModuleLoader__.load({ id: '${id}', factory: () => ({}) })`
  await writeFile(path.join(browser, 'client.js'), code)
  await promisify(execFile)(process.execPath, ['scripts/build.mjs', '--web-output', output, '--bundle-plugin', plugin],
    { cwd: path.resolve(import.meta.dirname, '..'), windowsHide: true })
  assert.deepEqual(await readdir(output), ['wwwroot'])
  const web = path.join(output, 'wwwroot')
  assert.equal(await readFile(path.join(web, 'plugins', id, 'client.js'), 'utf8'), code)
  const files = await readdir(web, { recursive: true })
  assert.deepEqual(files.filter(file => /(?:^|[/\\])(?:private|mcp|mcp-config)\.json$|\.(?:dll|exe)$/i.test(file)), [])
})
