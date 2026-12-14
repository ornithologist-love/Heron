// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { existsSync } from 'node:fs'
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { createInterface } from 'node:readline'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const dll = fileURLToPath(new URL('../dist/app/AiHost/maf/Heron.AI.MAF.dll', import.meta.url))

test('connector inventory follows runtime precedence without revealing endpoints, credentials or process arguments', {
  skip: !existsSync(dll) && 'requires npm run build', timeout: 30000
}, async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'orchard-mcp-'))
  const put = async (name, value) => {
    const file = path.join(root, name)
    await mkdir(path.dirname(file), { recursive: true })
    await writeFile(file, JSON.stringify(value))
    return file
  }
  const config = await put('config.json', { discoverLocalAgents: false, mcpConfigFile: 'host.json' })
  await put('host.json', { mcpServers: { Orchard: {
    command: 'fixture-only', args: ['fixture-only'], env: { SECRET: 'fixture-only' }
  } } })
  const url = 'https://garden.invalid/fixture-only'
  await put('maf/web/mcp.json', ['orchard', 'pear'].map(name => ({
    name, url, transport: 'sse', enabled: true, oauth: true
  })))
  await put('maf/agent-plugins/fruits/plugin.json', { name: 'fruits', version: '1.0.0' })
  await put('maf/agent-plugins/fruits/mcp.json', { mcpServers: { ORCHARD: { url }, Pear: { url }, Plum: { url } } })
  await put('maf/plugins.json', { fruits: true })

  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => /^(path|windir|systemroot|dotnet_root|temp|tmp)$/i.test(key)))
  const host = spawn('dotnet', [dll, '--web', '--state-dir', root, '--config', config], {
    env: { ...env, HOME: root, USERPROFILE: root, APPDATA: root, LOCALAPPDATA: root }, signal: t.signal, windowsHide: true
  })
  const exited = once(host, 'exit')
  t.after(async () => {
    host.stdin.end()
    await exited
    await rm(root, { recursive: true, force: true })
  })
  const [line] = await once(createInterface({ input: host.stdout }), 'line')
  const urlInfo = new URL(JSON.parse(line).url)
  const list = headers => fetch(urlInfo.origin + '/api/capabilities', {
    headers: { authorization: 'Bearer ' + urlInfo.searchParams.get('auth'), ...headers }, signal: t.signal
  })
  assert.equal((await list({ 'x-heron-workspace': 'remote' })).status, 403)
  const inventory = await (await list()).json()
  assert.doesNotMatch(JSON.stringify(inventory), /fixture-only/)
  const rows = inventory.servers.flatMap(group => group.servers).concat(inventory.personal)
  const source = name => {
    const found = rows.filter(row => row.name.toLowerCase() === name)
    assert.equal(found.length, 1)
    assert.equal(found[0].active, true)
    return found[0]
  }
  assert.equal(source('orchard').transport, 'stdio')
  assert.equal(source('pear').custom, true)
  assert.equal(source('pear').origin, new URL(url).origin)
  assert.equal(source('plum').package, 'fruits')
})
