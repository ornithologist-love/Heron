// Anchor: Docs/architecture/extensions.md
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { existsSync } from 'node:fs'
import { execFile } from 'node:child_process'
import { promisify } from 'node:util'
import { mkdir, mkdtemp, readFile, writeFile, rm } from 'node:fs/promises'
import { fileURLToPath } from 'node:url'
import path from 'node:path'
import { tmpdir } from 'node:os'

const win = process.platform === 'win32'
const host = fileURLToPath(new URL('../dist/app/AIHost/maf/' + (win ? 'HeronAI.exe' : 'Heron.AI.MAF.dll'), import.meta.url))
test('an installed skill requires activation and a reinstall cannot inherit the grant', {
  timeout: 30000, skip: !existsSync(host) && 'requires npm run build'
}, async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'orchard-profile-'))
  t.after(() => rm(root, { recursive: true, force: true }))
  const dir = name => path.join(root, name)
  const state = dir('profile')
  const plugin = dir('fruit')
  const entry = path.join(plugin, 'skills', 'peach')
  await mkdir(entry, { recursive: true })
  await writeFile(path.join(plugin, 'plugin.json'), JSON.stringify({
    $schema: 'https://agent-plugins.org/schemas/1.0.0/plugin.schema.json', name: 'fruit', version: '1.0.0'
  }))
  await writeFile(path.join(plugin, 'skills', 'README.md'), '# Catalog')
  await writeFile(path.join(entry, 'SKILL.md'), '---\nname: peach\ndescription: Describe one peach.\n---\nDescribe a fruit.')
  const request = dir('request')
  await mkdir(request)
  await writeFile(path.join(request, 'request.json'), JSON.stringify({
    protocol: 1, stateRoot: state, localRoot: root, runDirectory: request, access: 'none', mcp: []
  }))
  await mkdir(path.join(state, 'maf', 'web'), { recursive: true })
  await writeFile(path.join(state, 'maf', 'web', 'models.json'), JSON.stringify([
    { id: 'tree', endpoint: 'http://127.0.0.1:1', api: 'openai-completions', model: 'leaf' }
  ]))
  const env = { PATH: win ? '' : process.env.PATH, HOME: root, USERPROFILE: root, TEMP: root, TMP: root,
    SystemRoot: process.env.SystemRoot, APPDATA: root, LOCALAPPDATA: root, DOTNET_ROOT: win ? dir('absent') : process.env.DOTNET_ROOT }
  const run = (...args) => promisify(execFile)(win ? host : 'dotnet', win ? args : [host, ...args],
    { cwd: root, env, windowsHide: true, signal: t.signal })
  const manage = (...args) => run('--agent-plugin', ...args, '--state-dir', state)
  const skills = async () => {
    await run('--automation', request, '--capabilities')
    return JSON.parse(await readFile(path.join(request, 'capabilities.json'), 'utf8')).skills.map(s => s.name)
  }
  await manage('install', plugin)
  assert.deepEqual(await skills(), [])
  await manage('enable', 'fruit')
  assert.deepEqual(await skills(), ['peach'])
  await manage('export', 'fruit', '--output', dir('plugin.zip'))
  await manage('remove', 'fruit')
  await manage('install', dir('plugin.zip'))
  assert.deepEqual(await skills(), [])
})
