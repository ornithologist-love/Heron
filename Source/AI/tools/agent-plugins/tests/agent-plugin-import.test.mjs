import assert from 'node:assert/strict'
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { test } from 'node:test'
import { zipSync } from 'fflate'
import { prepareAgentPlugin } from '../import-manager.mjs'
import { MCP_SCHEMA, PLUGIN_SCHEMA } from '../manifest.mjs'

// Anchor: Docs/architecture/extensions.md#import-agent-plugin

const manifest = JSON.stringify({ $schema: PLUGIN_SCHEMA, name: 'fixture-import' })
const config = JSON.stringify({ $schema: MCP_SCHEMA, mcpServers: { local: { type: 'stdio', command: 'node', args: ['--version'] } } })
const skill = '---\nname: fixture-skill\ndescription: A fixture skill\n---\nFixture text.'
const zip = () => zipSync({
  'fixture-import/plugin.json': Buffer.from(manifest),
  'fixture-import/mcp.json': Buffer.from(config),
  'fixture-import/skills/fixture-skill/SKILL.md': Buffer.from(skill),
})

async function fixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'agent-plugin-preview-'))
  t.after(() => rm(root, { recursive: true, force: true }))
  const output = path.join(root, 'converted')
  const prepare = async input => {
    const snapshot = await prepareAgentPlugin(input, { output })
    t.after(snapshot.discard)
    return snapshot
  }
  return { prepare, root, output }
}

test('a wrapped ZIP yields only the selected snapshot after local confirmation', async t => {
  const { prepare, root, output } = await fixture(t)
  const file = path.join(root, 'source.zip')
  await writeFile(file, zip())
  const { preview, commit } = await prepare({ directory: file })
  assert.equal(preview.format, 'standard')
  assert.deepEqual(preview.servers, [{ id: 'local', command: 'node', args: ['--version'] }])
  assert.deepEqual(preview.skills, [{ name: 'fixture-skill' }])
  const request = { serverIds: ['local'], skillNames: ['fixture-skill'], allowStdio: false }
  await assert.rejects(commit(request), /stdio/)
  await assert.rejects(readFile(path.join(output, 'plugin.json')), { code: 'ENOENT' })
  await writeFile(file, Buffer.from('Source changed after the preview.'))
  await commit({ ...request, allowStdio: true })
  assert.equal(JSON.parse(await readFile(path.join(output, 'plugin.json'), 'utf8')).name, 'fixture-import')
  assert.equal(await readFile(path.join(output, 'skills', 'fixture-skill', 'SKILL.md'), 'utf8'), skill)
  await assert.rejects(commit({ ...request, allowStdio: true }), /过期/)
  assert.equal(await readFile(file, 'utf8'), 'Source changed after the preview.')
})

test('selection excludes unconfirmed stdio and rejects corrupt skills at preview', async t => {
  const { prepare, root, output } = await fixture(t)
  const source = path.join(root, 'broken')
  await mkdir(path.join(source, 'skills', 'fixture-skill'), { recursive: true })
  await writeFile(path.join(source, 'plugin.json'), manifest)
  await writeFile(path.join(source, 'skills', 'fixture-skill', 'SKILL.md'), 'Invalid metadata')
  await assert.rejects(prepare({ directory: source }), /SKILL\.md/)
  const { commit } = await prepare({ zipBytes: zip() })
  await commit({ serverIds: [], skillNames: ['fixture-skill'], allowStdio: false })
  assert.deepEqual(JSON.parse(await readFile(path.join(output, 'mcp.json'), 'utf8')).mcpServers, {})
})

test('a failed import never replaces an existing output or changes the source', async t => {
  const { prepare, root, output } = await fixture(t)
  const file = path.join(root, 'source.zip')
  const original = Buffer.from(zip())
  await writeFile(file, original)
  const { commit } = await prepare({ directory: file })
  await mkdir(output)
  await writeFile(path.join(output, 'plugin.json'), 'existing content')
  await assert.rejects(commit({ serverIds: [], skillNames: ['fixture-skill'] }), /已存在/)
  assert.equal(await readFile(path.join(output, 'plugin.json'), 'utf8'), 'existing content')
  assert.deepEqual(await readFile(file), original)
})
