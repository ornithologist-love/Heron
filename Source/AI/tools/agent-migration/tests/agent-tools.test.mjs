// Anchor: Docs/architecture/extensions.md#本机-agent
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { agentLocations, applyMigration, previewMigration } from '../migration.mjs'

async function fixture(t) {
  const home = await fs.mkdtemp(path.join(os.tmpdir(), 'heron-agent-tools-'))
  t.after(() => fs.rm(home, { recursive: true, force: true }))
  return agentLocations(home, {})
}

async function write(file, contents, time) {
  await fs.mkdir(path.dirname(file), { recursive: true })
  await fs.writeFile(file, contents)
  await fs.utimes(file, new Date(time), new Date(time))
}

const earlier = Date.UTC(2020, 0, 1)
const later = Date.UTC(2020, 0, 2)
const select = row => ({ key: row.key, revision: row.revision })

test('skill migration compares nested file times and preserves them on the target', async t => {
  const locations = await fixture(t)
  const root = path.join(locations.codex.skills[0], 'example')
  await write(path.join(root, 'SKILL.md'), '# Mock skill', earlier)
  await write(path.join(root, 'references', 'fixture.txt'), 'A reference', later)
  const options = { source: 'codex', destination: 'agy', kind: 'skills' }
  const [row] = await previewMigration(options, locations)
  assert.equal(row.sourceTime, later)
  assert.equal(row.newest, 'source')
  assert.deepEqual(await applyMigration({ ...options, entries: [select(row)] }, locations), { applied: 1 })
  const [updated] = await previewMigration(options, locations)
  assert.equal(updated.newest, 'same')
  assert.equal(await fs.readFile(path.join(locations.agy.skills[0], 'example/references/fixture.txt'), 'utf8'), 'A reference')
})

test('MCP migration checks preview revisions and writes portable entries only', async t => {
  const locations = await fixture(t)
  const codex = locations.codex.mcp
  const cursor = locations.cursor.mcp
  const source = '[mcp_servers.fixture]\nurl = "https://example.test/mcp"\nhttp_headers = { Authorization = "fixture-only" }'
  await write(codex, source, later)
  await write(cursor, JSON.stringify({ extra: true, mcpServers: { fixture: { url: 'https://other.test/mcp', headers: { Authorization: 'old-fixture' } } } }), earlier)
  const options = { source: 'codex', destination: 'cursor', kind: 'mcp' }
  const [row] = await previewMigration(options, locations)
  assert.equal(row.newest, 'source')
  assert.equal(row.needsCredentials, true)
  await fs.utimes(codex, new Date(earlier), new Date(earlier))
  await assert.rejects(applyMigration({ ...options, entries: [select(row)] }, locations), /重新预览/)
  const [current] = await previewMigration(options, locations)
  await applyMigration({ ...options, entries: [select(current)] }, locations)
  assert.deepEqual(JSON.parse(await fs.readFile(cursor, 'utf8')), {
    extra: true, mcpServers: { fixture: { url: 'https://example.test/mcp' } },
  })
})
