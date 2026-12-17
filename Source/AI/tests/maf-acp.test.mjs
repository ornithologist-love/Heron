// Anchor: Docs/architecture/HOST-INTEGRATION.md
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createServer } from 'node:http'
import { once } from 'node:events'
import { spawn } from 'node:child_process'
import { createInterface } from 'node:readline'
import { existsSync } from 'node:fs'
import { mkdtemp, mkdir, rm } from 'node:fs/promises'
import { fileURLToPath } from 'node:url'
import path from 'node:path'
import os from 'node:os'

const dll = fileURLToPath(new URL('../dist/app/AIHost/maf/Heron.AI.MAF.dll', import.meta.url))
test('ACP cancellation releases a pending approval and only committed turns survive load', {
  skip: !existsSync(dll) && 'requires npm run build', timeout: 30000
}, async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'agent-protocol-'))
  const cwd = path.join(root, 'orchard')
  await mkdir(cwd)
  let calls = 0
  const server = createServer(async (req, res) => {
    if (req.url === '/catalog') return res.end(JSON.stringify({ schema_version: 1, providers: { mock: {
      transport: 'llm', api: 'openai-completions', base_url: origin + '/v1', models: [{ id: 'fruit' }] } } }))
    const delta = ++calls === 1 ? { tool_calls: [{ index: 0, id: 'f', type: 'function', function: {
      name: 'apply_patch', arguments: JSON.stringify({ input: '*** Begin Patch\n*** Add File: plant.txt\n+fig\n*** End Patch' })
    } }] } : { content: 'plum' }
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    for (const [value, reason] of [[{ role: 'assistant' }], [delta], [{}, delta.tool_calls ? 'tool_calls' : 'stop']])
      res.write('data: ' + JSON.stringify({ id: 'sample', created: 1, model: 'fruit', object: 'chat.completion.chunk',
        choices: [{ index: 0, delta: value, finish_reason: reason ?? null }] }) + '\n\n')
    res.end('data: [DONE]\n\n')
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  const origin = 'http://127.0.0.1:' + server.address().port
  let host, closed, lines
  async function stop() { host?.stdin.end(); await closed }
  t.after(async () => {
    await stop()
    server.closeAllConnections(); server.close()
    await rm(root, { recursive: true, force: true })
  })
  function send(message) { host.stdin.write(JSON.stringify({ jsonrpc: '2.0', ...message }) + '\n') }
  async function next() { return JSON.parse((await lines.next()).value) }
  async function start() {
    const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => /^(path|windir|systemroot|dotnet_root)$/i.test(k)))
    host = spawn('dotnet', [dll, '--acp', '--workspace', cwd, '--state-dir', root], { windowsHide: true,
      signal: t.signal, env: { ...env, HOME: root, USERPROFILE: root, HERON_MAF_PROVIDER_CATALOG: origin + '/catalog' } })
    closed = once(host, 'exit')
    lines = createInterface({ input: host.stdout })[Symbol.asyncIterator]()
    send({ id: 1, method: 'initialize', params: { protocolVersion: 1, clientCapabilities: {} } })
    assert.equal((await next()).result.protocolVersion, 1)
  }
  await start()
  send({ id: 2, method: 'session/new', params: { cwd, mcpServers: [] } })
  const { sessionId } = (await next()).result
  const prompt = (id, text) => send({ id, method: 'session/prompt', params: { sessionId, prompt: [{ type: 'text', text }] } })
  prompt(3, 'plant')
  assert.equal((await next()).params.update.sessionUpdate, 'tool_call')
  const permission = await next()
  assert.equal(permission.method, 'session/request_permission')
  send({ method: 'session/cancel', params: { sessionId } })
  assert.equal((await next()).result.stopReason, 'cancelled')
  send({ id: permission.id, result: { outcome: { outcome: 'selected', optionId: 'allow_once' } } })
  prompt(4, 'fruit')
  assert.equal((await next()).params.update.content.text, 'plum')
  assert.equal((await next()).result.stopReason, 'end_turn')
  assert.equal(existsSync(path.join(cwd, 'plant.txt')), false)
  await stop()
  await start()
  send({ id: 5, method: 'session/load', params: { sessionId, cwd, mcpServers: [] } })
  assert.equal((await next()).params.update.content.text, 'fruit')
  assert.equal((await next()).params.update.content.text, 'plum')
  assert.equal((await next()).id, 5)
  assert.equal(calls, 2)
})
