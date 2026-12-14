// Anchor: Docs/guides/release.md#本地成品
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { bundleNode } from '../scripts/node-runtime.mjs'

test('Linux x64 bundling rejects an unpinned executable before writing output', async t => {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'bundle-node-'))
  t.after(() => fs.rm(root, { recursive: true, force: true }))
  await fs.writeFile(path.join(root, 'node-runtime.json'), JSON.stringify({
    version: process.version, platforms: { 'linux-x64': { sha256: '0'.repeat(64) } },
  }))
  const output = path.join(root, 'output')
  await assert.rejects(bundleNode(root, output, 'linux-x64'), /pinned official Node/)
  await assert.rejects(fs.access(output), { code: 'ENOENT' })
})
