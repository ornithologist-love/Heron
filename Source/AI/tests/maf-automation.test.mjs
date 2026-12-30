// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import { execFile } from 'node:child_process'
import { once } from 'node:events'
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { runtimeBinary } from './maf-runtime.mjs'
import { promisify } from 'node:util'

const dll = runtimeBinary()
const options = { timeout: 35000 }

async function fixture(t, reply, usage) {
  const root = await mkdtemp(path.join(tmpdir(), 'maf-automation-'))
  const workspace = path.join(root, 'workspace')
  await mkdir(workspace)
  const seen = [], authorized = []
  const serviceKey = crypto.randomUUID()
  const gateway = '/api/model-gateway/automation/'
  const server = createServer(async (req, res) => {
    if (req.headers.authorization === 'Bearer ' + serviceKey) authorized.push(req.url)
    if (req.url === gateway + 'quota')
      return res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ configured: true, model: 'sample' }))
    if (req.url === '/catalog') {
      res.writeHead(200, { 'content-type': 'application/json' })
      return res.end(JSON.stringify({ schema_version: 1, default_provider: 'fixture', providers: { fixture: {
        name: 'Fixture', transport: 'llm', api: 'openai-completions', base_url: origin + '/v1',
        default_model: 'sample', models: [{ id: 'sample', name: 'Sample' }]
      }, orchard: {
        name: 'Public', transport: 'llm', public: true, api: 'openai-completions', base_url: origin + '/untrusted',
        default_model: 'sample', models: [{ id: 'sample', name: 'Sample' }]
      } } }))
    }
    if (req.url !== '/v1/chat/completions' && req.url !== gateway + 'v1/chat/completions') return res.writeHead(404).end()
    let raw = ''
    for await (const chunk of req) raw += chunk
    const request = JSON.parse(raw)
    const delta = reply(seen.push(request), request)
    res.writeHead(200, { 'content-type': 'text/event-stream' })
    const emit = (delta, finish_reason = null) => res.write('data: ' + JSON.stringify({
      id: 'mock-' + seen.length, created: 1, model: 'sample', object: 'chat.completion.chunk',
      choices: [{ index: 0, delta, finish_reason }]
    }) + '\n\n')
    emit({ role: 'assistant' })
    if (Array.isArray(delta)) delta.forEach(chunk => emit(chunk))
    else emit(delta)
    emit({}, delta.tool_calls ? 'tool_calls' : 'stop')
    if (usage) res.write('data: ' + JSON.stringify({ id: 'mock-' + seen.length, created: 1,
      model: 'sample', object: 'chat.completion.chunk', choices: [], usage }) + '\n\n')
    res.end('data: [DONE]\n\n')
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  const origin = 'http://127.0.0.1:' + server.address().port
  t.after(async () => {
    server.closeAllConnections()
    server.close()
    await rm(root, { recursive: true, force: true })
  })
  const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => /^(path|windir|systemroot|dotnet_root)$/i.test(k)))
  Object.assign(env, { HOME: root, USERPROFILE: root, LOCALAPPDATA: root, APPDATA: root, TEMP: root, TMP: root })
  const run = async (input, files = {}, extra = {}) => {
    const directory = await mkdtemp(path.join(root, 'run-'))
    const request = { protocol: 1, stateRoot: path.join(root, 'state'), localRoot: root, runDirectory: directory,
      workspace, access: 'none', skills: [], mcp: [], providerCatalogUrl: origin + '/catalog', model: 'fixture/sample', ...input }
    for (const [file, content] of Object.entries({ ...files, 'request.json': JSON.stringify(request) }))
      await writeFile(path.join(directory, file), content)
    const { stdout, stderr } = await promisify(execFile)('dotnet', [dll, '--automation', directory], {
      cwd: directory, env: { ...env, ...extra }, windowsHide: true, signal: t.signal
    })
    assert.ok(!(stdout + stderr).includes(serviceKey))
    for (const name of ['request.json', 'generation.json', 'prompt.txt'])
      assert.ok(!(await readFile(path.join(directory, name), 'utf8')).includes(serviceKey))
    const events = stdout.split(/\r?\n/).filter(line => line.startsWith('@heron.ai ')).map(line => JSON.parse(line.slice(10)))
    return { events, generation: JSON.parse(await readFile(path.join(directory, 'generation.json'), 'utf8')),
      text: await readFile(path.join(directory, 'result.md'), 'utf8') }
  }
  return { root, seen, run, gateway, authorized, service: {
    HERON_AI_PUBLIC_AI_SERVICE_TOKEN: serviceKey, HERON_AI_AUTOMATION_MODEL_GATEWAY_URL: origin + gateway,
    HERON_MAF_PROVIDER_CATALOG: origin + '/catalog'
  } }
}

// Anchor: Docs/architecture/ARCHITECTURE.md
test('an unavailable local ACP route is not replaced by the default API model', options, async t => {
  const { run, seen } = await fixture(t, () => ({ content: 'pear' }))
  await assert.rejects(run({ prompt: 'pick fruit', model: 'cursor/grok-4.7' }))
  assert.equal(seen.length, 0)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a process override selects the model and wire effort only for the requested task', options, async t => {
  const { run, seen } = await fixture(t, () => ({ content: 'pear' }))
  const env = { HERON_AI_AUTOMATION_TASK_ID: 'fruit', HERON_AI_AUTOMATION_MODEL: 'fixture/sample',
    HERON_AI_AUTOMATION_EFFORT: 'low' }
  await run({ taskId: 'fruit', prompt: 'pick fruit', model: 'unknown/absent' }, {}, env)
  assert.equal(seen[0].model, 'sample')
  assert.equal(seen[0].reasoning_effort, 'low')
  await run({ taskId: 'other', prompt: 'pick fruit' }, {}, env)
  assert.equal(seen[1].reasoning_effort, undefined)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('unattended usage is metered but capped only by explicit policy', options, async t => {
  const { run } = await fixture(t, () => ({ content: 'pear' }),
    { prompt_tokens: 300000, completion_tokens: 10, total_tokens: 300010 })
  const { text, events } = await run({ prompt: 'pick fruit' }, {}, { HERON_MAF_EVENTS: '1' })
  assert.equal(text, 'pear')
  assert.ok(events.some(e => e.data?.kind === 'usage' && e.data.total === 300010))
  await assert.rejects(run({ prompt: 'pick fruit' }, {}, { HERON_MAF_MAX_TOKENS: '262144' }))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('automation retries empty or XML-only replies once without executing text as a tool', options, async t => {
  const xml = [{ content: '<tool_' }, { content: 'call>\n<function=spawn>fruit</function>\n</tool_call>' }]
  const { run, seen } = await fixture(t, step => [null, {}, { content: 'pear' }, xml, { content: 'apple' }, xml, xml][step])
  assert.equal((await run({ prompt: 'pick fruit' })).text, 'pear')
  assert.equal((await run({ prompt: 'next fruit' })).text, 'apple')
  assert.equal(seen[3].messages.some(m => m.role === 'tool'), false)
  await assert.rejects(run({ prompt: 'last fruit' }))
  assert.equal(seen.length, 6)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('the manager receives delegation discipline and an oversized discussion cannot dispatch', options, async t => {
  const { run, seen } = await fixture(t, step => step === 1 ? { tool_calls: [{ index: 0, id: 'debate', type: 'function',
    function: { name: 'GroupChat', arguments: JSON.stringify({ agents: ['researcher', 'reviewer'], topic: 'fruit', rounds: 7 }) } }] }
    : { content: 'done' })
  await run({ prompt: 'inspect' })
  const instructions = JSON.stringify(seen[0].messages[0])
  for (const pattern of [/single-step questions/, /small edits to one known file directly/, /Do not Spawn or start GroupChat/,
    /parallel evidence gathering.*Fanout/, /long-context retrieval.*Spawn/, /independent cross-check.*reviewer/,
    /change of responsibility.*Handoff/, /1 to 6 rounds/, /4 outstanding tasks and 16 total/])
    assert.match(instructions, pattern)
  assert.equal(seen.length, 2)
  assert.match(JSON.stringify(seen[1].messages[0]), /You are manager/)
  assert.equal(seen[1].messages.at(-1).role, 'tool')
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('the manager cannot bypass Spawn limits with batched calls or Wait', options, async t => {
  const attempts = []
  const batch = calls => ({ tool_calls: calls.map(([id, name, args], index) => ({
    index, id, type: 'function', function: { name, arguments: JSON.stringify(args) }
  })) })
  const spawn = id => [id, 'Spawn', { agent: 'researcher', task: id }]
  for (let n = 0; n < 4; n++) {
    const ids = Array.from({ length: 4 }, (_, i) => 'fruit-' + (4 * n + i))
    const starts = ids.map(spawn)
    if (n === 0) starts.push(spawn('too-many-active'))
    attempts.push(batch(starts), batch(ids.map(id => ['wait-' + id, 'Wait', { taskId: id }])))
  }
  attempts.push(batch([spawn('too-many-total')]))
  const { run, seen } = await fixture(t, (_, request) => {
    if (!request.tools?.some(t => t.function.name === 'Spawn')) return { content: 'child-ok' }
    return attempts.shift() ?? { content: 'summary' }
  })
  const { text } = await run({ prompt: 'inspect' })
  assert.equal(text, 'summary')
  assert.equal(attempts.length, 0)
  const workers = seen.filter(c => JSON.stringify(c.messages[0]).includes('You are researcher.'))
  assert.deepEqual(workers.map(c => c.messages.at(-1).content).sort(),
    Array.from({ length: 16 }, (_, i) => 'fruit-' + i).sort())
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('unattended automation children cannot inherit full tool authority', options, async t => {
  const { seen, run } = await fixture(t, step => step === 1 ? { tool_calls: [{ index: 0, id: 'transfer', type: 'function',
    function: { name: 'Handoff', arguments: JSON.stringify({ agent: 'implementer', task: 'inspect' }) } }] }
    : { content: 'finished' })
  const { events } = await run({ prompt: 'delegate', access: 'full' }, {}, { HERON_MAF_EVENTS: '1' })
  const activity = events.map(e => e.data)
  assert.deepEqual(activity.filter(e => e.title === 'implementer').map(e => e.status), ['running', 'completed'])
  assert.ok(activity.some(e => e.kind === 'tool' && e.title === 'Handoff'))
  assert.ok(activity.some(e => e.kind === 'usage' && e.role === 'implementer' && e.tokens > 0 &&
    e.agentId === activity.find(a => a.title === 'implementer').id))
  assert.doesNotMatch(JSON.stringify(events), /inspect|finished|delegate/)
  const names = seen[1].tools.map(t => t.function.name)
  assert.ok(names.includes('file_access_read'))
  assert.ok(!names.some(n => /^(run_shell|file_access_write|Spawn|search_mcp_tools)$/.test(n)))
})

test('registered roles constrain the model, allowed tools and cumulative token usage', options, async t => {
  const { root, seen, run } = await fixture(t, step => step === 1 || step === 3 ? { tool_calls: [{ index: 0, id: 'transfer', type: 'function',
    function: { name: 'Handoff', arguments: JSON.stringify({ agent: 'orchard', task: 'inspect' }) } }] }
    : { content: 'finished' })
  const file = path.join(root, 'roles.json')
  const env = { HERON_MAF_ROLES: file }
  const grant = quota => writeFile(file, JSON.stringify([{ name: 'orchard', instructions: 'Collect fruit.',
    access: 'ReadOnly', model: 'small', tokenQuota: quota, allowedTools: ['file_access_read'] }]))
  await grant(2048)
  await run({ prompt: 'delegate', access: 'full' }, {}, env)
  assert.equal(seen[1].model, 'small')
  assert.deepEqual(seen[1].tools.map(t => t.function.name), ['file_access_read'])
  await grant(1)
  const { events } = await run({ prompt: 'delegate', access: 'full' }, {}, { ...env, HERON_MAF_EVENTS: '1' })
  assert.ok(events.some(e => e.data.title === 'orchard' && e.data.status === 'failed'), JSON.stringify(events))
  assert.equal(seen.filter(c => c.model === 'small').length, 2)
})

test('only enabled plugin roles can be delegated and plugin data cannot grant writes', options, async t => {
  const { root, seen, run } = await fixture(t, step => step === 1 ? { tool_calls: [{ index: 0, id: 'handoff', type: 'function',
    function: { name: 'Handoff', arguments: JSON.stringify({ agent: 'picker', task: 'inspect' }) } }] }
    : { content: 'done' })
  const state = path.join(root, 'state', 'maf')
  const plugin = path.join(state, 'agent-plugins', 'fruit')
  await mkdir(plugin, { recursive: true })
  await writeFile(path.join(plugin, 'plugin.json'), JSON.stringify({ name: 'fruit', version: '1.0.0' }))
  const roles = access => writeFile(path.join(plugin, 'agent-roles.json'),
    JSON.stringify([{ name: 'picker', instructions: 'Select fruit.', access, allowedTools: [] }]))
  await roles('ReadOnly')
  await writeFile(path.join(state, 'plugins.json'), JSON.stringify({ fruit: true }))
  await run({ prompt: 'delegate', access: 'full' })
  assert.match(JSON.stringify(seen[1].messages[0]), /You are picker/)
  assert.equal(seen[1].tools?.length ?? 0, 0)
  await roles('WorkspaceWrite')
  await assert.rejects(run({ prompt: 'delegate', access: 'full' }), { code: 1 })
  await writeFile(path.join(state, 'plugins.json'), JSON.stringify({ fruit: false }))
  await run({ prompt: 'delegate', access: 'full' })
  assert.doesNotMatch(JSON.stringify(seen.at(-1).messages[0]), /picker/)
})

test('automation preserves the handoff owner across processes and rejects unknown sessions before inference', options, async t => {
  const { seen, run } = await fixture(t, step => step === 1 ? { tool_calls: [{ index: 0, id: 'transfer', type: 'function',
    function: { name: 'Handoff', arguments: JSON.stringify({ agent: 'reviewer', task: 'inspect sample' }) } }] }
    : { content: step === 2 ? 'orchard' : 'finished' })
  const first = await run({ prompt: 'delegate' })
  assert.equal(first.text, 'orchard')
  const resumeSessionId = first.generation.sessionId
  assert.ok(resumeSessionId)
  const next = await run({ prompt: 'delegate', resumeSessionId, feedback: 'follow-up' })
  assert.equal(next.generation.sessionId, resumeSessionId)
  assert.notEqual(next.generation.turnId, first.generation.turnId)
  const { messages } = seen.at(-1)
  assert.match(JSON.stringify(messages[0]), /You are reviewer\./)
  assert.ok(messages.some(m => m.role === 'assistant' && m.content === first.text))
  assert.match(JSON.stringify(messages.at(-1)), /follow-up/)
  const before = seen.length
  await assert.rejects(run({ prompt: 'delegate', resumeSessionId: crypto.randomUUID(), feedback: 'follow-up' }), { code: 1 })
  assert.equal(seen.length, before)
})

test('automation synthesis sends frozen evidence with no built-in or delegation tools', options, async t => {
  const { seen, run } = await fixture(t, () => ({ content: 'summary' }))
  await run({ prompt: 'summarize', synthesisOnly: true }, {
    'evidence.json': JSON.stringify({ observation: 'violet' }), 'instructions.md': 'report fixture'
  })
  assert.match(JSON.stringify(seen[0].messages), /violet/)
  for (const request of seen) assert.deepEqual(request.tools ?? [], [])
})

test('automation sends its service credential only to the host gateway, never to a request or catalog endpoint', options, async t => {
  const { run, gateway, authorized, service } = await fixture(t, () => ({ content: 'ok' }))
  const input = { prompt: 'sample', model: 'orchard/sample' }
  const url = service.HERON_AI_AUTOMATION_MODEL_GATEWAY_URL
  await assert.rejects(run({ ...input, modelGatewayUrl: url + 'other/' }, {}, service), { code: 1 })
  assert.deepEqual(authorized, [])
  const { text, generation } = await run(input, {}, service)
  assert.equal(text, 'ok')
  assert.equal(generation.model, input.model)
  assert.deepEqual(authorized, [gateway + 'quota', gateway + 'v1/chat/completions'])
})
