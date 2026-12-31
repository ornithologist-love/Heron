// Anchor: Docs/architecture/ARCHITECTURE.md#native-model-turn
import assert from 'node:assert/strict'
import path from 'node:path'
import test from 'node:test'
import { build } from 'esbuild'

const root = path.join(import.meta.dirname, '../packages/dsh-web')

test('the session model picker narrows to the current provider when the first prompt is accepted', async () => {
  const { outputFiles } = await build({
    stdin: {
      contents: `export { ModelDirectory } from './clients/client-ui-model-selection/client/directory.ts'
        export { createSnapshotStore } from './shell-src/store/index.ts'`,
      resolveDir: root,
    },
    alias: { '@deepseek-ai/dsh-client-store': path.join(root, 'shell-src/store/index.ts') },
    bundle: true, format: 'esm', write: false,
  })
  const { ModelDirectory, createSnapshotStore } = await import('data:text/javascript;base64,' +
    Buffer.from(outputFiles[0].contents).toString('base64'))
  const selected = { provider: 'fixture', model: 'model-a' }
  const groups = [
    { id: selected.provider, models: [{ id: selected.model }, { id: 'model-b' }] },
    { id: 'cursor', models: [{ id: 'fixture-acp' }] },
  ]
  const value = { default: selected, groups, failures: [] }
  const catalog = { store: createSnapshotStore({ status: 'ready', value }), reasoningFor: () => undefined }
  const projection = createSnapshotStore({ next: selected, lastUsed: null })
  const draft = createSnapshotStore({ blank: true })
  const otherDraft = createSnapshotStore({ blank: true })
  const directory = new ModelDirectory({}, 'one', () => true, catalog, projection, draft)
  const other = new ModelDirectory({}, 'two', () => true, catalog, projection, otherDraft)
  try {
    assert.deepEqual(directory.store.getSnapshot().groups, groups)
    draft.set({ blank: false })
    assert.deepEqual(directory.store.getSnapshot().groups, [groups[0]])
    assert.deepEqual(other.store.getSnapshot().groups, groups)
  } finally {
    directory.dispose()
    other.dispose()
  }
})
