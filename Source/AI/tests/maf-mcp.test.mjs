// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { existsSync } from 'node:fs'
import { mkdtemp, rm, writeFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { createInterface } from 'node:readline'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const dll = fileURLToPath(new URL('../dist/app/AIHost/maf/Heron.AI.MAF.dll', import.meta.url))
const stdio = `
import { createInterface } from 'node:readline'
let name = 'echo'
for await (const line of createInterface({input:process.stdin})) {
  const {id,method,params} = JSON.parse(line)
  if (id == null) continue
  if (!['initialize','tools/list','tools/call'].includes(method)) {
    console.log(JSON.stringify({jsonrpc:'2.0',id,error:{code:-32601,message:'unsupported'}}))
    continue
  }
  let result
  if (method === 'initialize') result = {protocolVersion:params.protocolVersion, capabilities:{tools:{listChanged:true}},serverInfo:{name:'local',version:'1'}}
  if (method === 'tools/list') result = {tools:[{name,inputSchema:{type:'object',properties:{}}}]}
  if (method === 'tools/call') {
    result = {content:[{type:'text',text:process.env.HERON_MAF_API_KEY ? 'inherited' : 'local-' + params.name}]}
    if (name === 'echo') {
      name = 'next'
      console.log(JSON.stringify({jsonrpc:'2.0',method:'notifications/tools/list_changed'}))
      // Deliver the change while the old call is still running.
      await new Promise(resolve => setTimeout(resolve, 200))
    }
  }
  console.log(JSON.stringify({jsonrpc:'2.0',id,result}))
}`

test('MCP namespaces, re-list and per-call approval survive a live catalog change', {
  skip: !existsSync(dll) && 'requires the npm run build payload', timeout: 30000
}, async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'maf-mcp-'))
  const config = path.join(root, 'mcp.json')
  const script = path.join(root, 'server.mjs')
  const names = ['mcp__local__echo', 'mcp__local__next', 'mcp__remote__echo']
  const snapshots = [], approvals = [], tokens = []
  const server = createServer(async (req, res) => {
    let raw = ''
    for await (const chunk of req) raw += chunk
    if (!raw) return res.writeHead(405).end()
    const body = JSON.parse(raw)
    if (req.url === '/mcp') {
      if (body.id == null) return res.writeHead(202).end()
      if (!['initialize', 'tools/list', 'tools/call'].includes(body.method))
        return res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({
          jsonrpc: '2.0', id: body.id, error: { code: -32601, message: 'unsupported' }
        }))
      tokens.push(req.headers.authorization)
      const result = body.method === 'initialize'
        ? { protocolVersion: body.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'remote', version: '1' } }
        : body.method === 'tools/list' ? { tools: [{ name: 'echo', inputSchema: { type: 'object', properties: {} } }] }
          : { content: [{ type: 'text', text: 'remote-' + body.params.name }] }
      return res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: body.id, result }))
    }
    const i = snapshots.push(body) - 1
    const call = names[i]
    const delta = call ? { tool_calls: [{ index: 0, id: 'call' + i, type: 'function',
      function: { name: call, arguments: '{}' } }] } : { content: 'finished' }
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const event = (delta, finish_reason = null) => res.write('data: ' + JSON.stringify({
      id: 'mock-' + i, model: 'mock', created: 1, object: 'chat.completion.chunk',
      choices: [{ index: 0, delta, finish_reason }]
    }) + '\n\n')
    event({ role: 'assistant' })
    event(delta)
    event({}, call ? 'tool_calls' : 'stop')
    res.end('data: [DONE]\n\n')
  })
  t.after(async () => {
    server.closeAllConnections()
    server.close()
    await rm(root, { recursive: true, force: true })
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  const url = 'http://127.0.0.1:' + server.address().port
  await writeFile(script, stdio)
  await writeFile(config, JSON.stringify({ mcpServers: {
    local: { command: process.execPath, args: [script], failOnStartupError: true },
    remote: { url: url + '/mcp', bearerTokenEnv: 'FIXTURE_TOKEN', failOnStartupError: true },
    off: { disabled: true, command: 'nonexistent', failOnStartupError: true }
  } }))
  const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^HERON_|PROXY/i.test(k)))
  const child = spawn('dotnet', [dll, '--headless', '--interactive', url + '/v1', 'mock', path.join(root, 'state')], {
    windowsHide: true, signal: t.signal, env: { ...env, HERON_MAF_MCP_CONFIG: config, FIXTURE_TOKEN: 'mock-token', HERON_MAF_API_KEY: 'mock-key' }
  })
  let trace = ''
  createInterface({ input: child.stderr }).on('line', line => {
    trace += line + '\n'
    if (line.startsWith('[MAF] {')) approvals.push(JSON.parse(line.slice(6)).Name)
    const nonce = line.match(/^\[MAF\] \/approve ([0-9A-F]+)/)?.[1]
    if (nonce) child.stdin.write('/approve ' + nonce + '\n')
  })
  child.stdin.write('sample\n')
  const [code] = await once(child, 'close')
  assert.equal(code, 0, trace)
  const catalog = i => snapshots[i].tools.map(t => t.function.name).filter(n => n.startsWith('mcp__')).sort()
  assert.deepEqual(catalog(0), [names[0], names[2]])
  assert.deepEqual(catalog(1), [names[1], names[2]])
  assert.deepEqual(approvals, names)
  assert.ok(tokens.length >= 3 && tokens.every(token => token === 'Bearer mock-token'))
  const results = snapshots.at(-1).messages.filter(m => m.role === 'tool')
  for (const marker of ['local-echo', 'local-next', 'remote-echo']) assert.match(JSON.stringify(results), new RegExp(marker))
  assert.doesNotMatch(trace + JSON.stringify(snapshots), /mock-token|mock-key/)
})
