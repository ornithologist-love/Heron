// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { existsSync } from 'node:fs'
import { mkdtemp, rm } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { createInterface } from 'node:readline'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const dll = fileURLToPath(new URL('../dist/app/AIHost/maf/Heron.AI.MAF.dll', import.meta.url))

test('crash recovery reuses committed model decisions, child outcomes and host effects', {
  skip: !existsSync(dll) && 'requires the npm run build payload', timeout: 30000
}, async t => {
  const state = await mkdtemp(path.join(tmpdir(), 'maf-fixture-'))
  t.after(() => rm(state, { recursive: true, force: true }))
  let children = 0, dispatches = 0, models = 0
  const run = async (crash, prompt = 'sample', turnId = 'turn') => {
    const child = spawn('dotnet', [dll], { windowsHide: true, signal: t.signal,
      env: { ...process.env, HERON_MAF_MAX_CONCURRENCY: '1', HERON_MAF_MAX_TOKENS: '50' } })
    const end = once(child, 'close')
    const lines = createInterface({ input: child.stdout })
    const send = data => child.stdin.write(JSON.stringify(data) + '\n')
    send({ state, provider: 'fixture', model: 'mock', sessionId: 'chat', turnId, prompt,
      promptHash: 'fixture', orchestrate: true, tools: [{ name: 'echo', description: 'echo', parameters: { type: 'object' } }] })
    let text = ''
    try {
      for await (const line of lines) {
        const { kind, id, data, ...frame } = JSON.parse(line)
        if (kind === 'error') throw Error(frame.message)
        if (kind === 'text') text += frame.text
        if (kind === 'tool') {
          dispatches++
          if (crash === 'dispatch') { child.kill(); return }
          send({ id, done: true, concluded: false, isError: false, text: 'echoed' })
        }
        if (kind !== 'model') continue
        models++
        const stop = text => {
          send({ id, text })
          send({ id, done: true, usage: { totalTokens: 10 }, reason: 'stop', calls: [] })
        }
        if (!data.manager) { children++; stop('child'); continue }
        if (data.results.length === 2) {
          if (crash === 'model') { child.kill(); return }
          assert.equal(data.maxOutputTokens, 10)
          assert.deepEqual(data.previous.map(m => m.id), ['first', 'second'])
          assert.match(JSON.stringify(data.results), /child/)
          assert.equal(data.results[1].result, 'echoed')
          stop('complete')
          continue
        }
        const call = data.results.length === 0
          ? { id: 'first', name: 'Fanout', arguments: JSON.stringify({ agents: ['researcher', 'reviewer'], task: 'probe' }) }
          : { id: 'second', name: 'echo', arguments: '{}' }
        send({ id, done: true, usage: { totalTokens: 10 }, reason: 'tool-calls', calls: [call], reply: { role: 'assistant', id: call.id } })
      }
      return text
    } finally {
      if (child.exitCode == null && !child.killed) child.kill()
      await end
    }
  }
  await run('model')
  assert.equal(await run(false), 'complete')
  assert.equal(await run(false), 'complete')
  await assert.rejects(run(false, 'another prompt'), /Turn ID already bound/)
  assert.deepEqual({ children, dispatches, models }, { children: 2, dispatches: 1, models: 6 })
  await run('dispatch', 'probe', 'interrupted')
  await assert.rejects(run(false, 'probe', 'interrupted'), /uncertain/)
  assert.equal(dispatches, 2)
})
