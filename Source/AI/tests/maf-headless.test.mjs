// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { mkdtemp, mkdir, rm, writeFile, readdir, symlink } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { createInterface } from 'node:readline'
import test from 'node:test'
import { runtimeBinary } from './maf-runtime.mjs'

const dll = runtimeBinary()

test('skill and delegated workspace reads stay scoped on interactive EOF and unattended runs', {
  timeout: 30000
}, async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'maf-permission-'))
  const skills = path.join(root, 'skills')
  const workspace = path.join(root, 'workspace')
  await mkdir(path.join(skills, 'sample'), { recursive: true })
  await mkdir(workspace)
  await writeFile(path.join(skills, 'sample', 'SKILL.md'), '---\nname: sample\ndescription: Sample skill.\n---\nfixture-marker')
  await writeFile(path.join(skills, 'sample', 'guide.md'), 'resource-marker')
  const calls = [
    ['load_skill', { skillName: 'sample' }],
    ['read_skill_resource', { skillName: 'sample', resourceName: 'guide.md' }],
    ['file_access_write', { fileName: 'pending.txt', content: 'sample' }]
  ]
  const seen = []
  const server = createServer(async (req, res) => {
    let raw = ''
    for await (const chunk of req) raw += chunk
    const index = seen.push(JSON.parse(raw)) - 1
    const call = calls[index]
    const delta = call ? { tool_calls: [{ index: 0, id: 'call' + index, type: 'function',
      function: { name: call[0], arguments: JSON.stringify(call[1]) } }] } : { content: 'finished' }
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const event = (delta, finish_reason = null) => res.write('data: ' + JSON.stringify({
      id: 'mock-' + index, model: 'mock', created: 1, object: 'chat.completion.chunk',
      choices: [{ index: 0, delta, finish_reason }]
    }) + '\n\n')
    event({ role: 'assistant' })
    event(delta)
    event({}, call ? 'tool_calls' : 'stop')
    res.end('data: [DONE]\n\n')
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^HERON_|PROXY/i.test(k)))
  const endpoint = 'http://127.0.0.1:' + server.address().port + '/v1'
  const child = spawn('dotnet', [dll, '--headless', '--interactive', endpoint, 'mock', path.join(root, 'state')],
    { windowsHide: true, signal: t.signal, env: { ...env, HERON_MAF_SKILLS: skills, HERON_MAF_WORKSPACE: workspace } })
  const approvals = []
  let trace = ''
  createInterface({ input: child.stderr }).on('line', line => {
    trace += line + '\n'
    if (line.startsWith('[MAF] {')) approvals.push(JSON.parse(line.slice(6)).Name)
    if (line.startsWith('[MAF] /approve ')) child.stdin.end()
  })
  try {
    child.stdin.write('sample\n')
    const [code] = await once(child, 'close')
    assert.equal(code, 0, trace)
    assert.deepEqual(approvals, ['file_access_write'])
    assert.match(JSON.stringify(seen[1].messages.filter(m => m.role === 'tool')), /fixture-marker/)
    assert.match(JSON.stringify(seen[2].messages.filter(m => m.role === 'tool')), /resource-marker/)
    assert.deepEqual(await readdir(workspace), [])

    // The same roots in batch mode authorize delegated reads only, including for implementer.
    await writeFile(path.join(workspace, 'fruit.txt'), 'pear-marker')
    await writeFile(path.join(root, 'outside.txt'), 'outside-marker')
    await symlink(skills, path.join(workspace, 'link'), 'junction')
    await writeFile(path.join(skills, 'outside.txt'), 'outside-marker')
    calls.length = seen.length
    const first = calls.length
    const images = ['win32', 'linux'].includes(process.platform)
    const png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII='
    if (images) {
      await writeFile(path.join(workspace, 'fruit.png'), Buffer.from(png, 'base64'))
      calls.push(['view_image', { path: 'fruit.png' }])
    }
    calls.push(['Handoff', { agent: 'implementer', task: 'inspect fruit.txt' }],
      ['file_access_read', { fileName: 'fruit.txt' }], ['load_skill', { skillName: 'sample' }],
      ['file_access_read', { fileName: '../outside.txt' }], ['file_access_read', { fileName: 'link/outside.txt' }])
    const batch = spawn('dotnet', [dll, '--headless', endpoint, 'mock', path.join(root, 'batch')],
      { windowsHide: true, signal: t.signal, env: { ...env, HERON_MAF_SKILLS: skills, HERON_MAF_WORKSPACE: workspace } })
    let errors = ''
    batch.stderr.on('data', b => { errors += b })
    batch.stdin.end('delegate')
    assert.equal((await once(batch, 'close'))[0], 0, errors)
    const worker = seen.at(-1)
    if (images) {
      assert.ok(seen[first].tools.some(t => t.function.name === 'view_image'))
      assert.equal(seen[first + 1].messages.at(-1).content.find(p => p.type === 'image_url').image_url.url, 'data:image/png;base64,' + png)
      assert.ok(!worker.tools.some(t => t.function.name === 'view_image'))
    }
    assert.equal(seen.length, calls.length + 1)
    assert.match(JSON.stringify(worker.messages[0]), /You are implementer/)
    assert.ok(!worker.tools.some(t => /^(run_shell|file_access_write|Spawn|search_mcp_tools)$/.test(t.function.name)))
    const results = JSON.stringify(worker.messages.filter(m => m.role === 'tool'))
    assert.match(results, /pear-marker/)
    assert.match(results, /fixture-marker/)
    assert.doesNotMatch(results, /outside-marker/)
    assert.ok(!seen[0].tools.some(t => t.function.name === 'run_shell'))
  } finally {
    server.closeAllConnections()
    server.close()
    await rm(root, { recursive: true, force: true })
  }
})
