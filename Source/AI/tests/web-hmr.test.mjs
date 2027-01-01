// Anchor: Docs/architecture/HOST-INTEGRATION.md#h61-开发入口
import assert from 'node:assert/strict'
import test from 'node:test'
import { build } from 'esbuild'

test('failed entry replacement preserves the running factory and its lazy chunk until a new revision succeeds', async () => {
  const bundle = await build({
    absWorkingDir: import.meta.dirname,
    entryPoints: ['../packages/dsh-web/clients/client-modules/client/system.ts'],
    format: 'esm', bundle: true, write: false,
  })
  const { ClientModuleSystem } = await import('data:text/javascript;base64,' + Buffer.from(bundle.outputFiles[0].contents).toString('base64'))
  const id = 'sample'
  const url = 'plugins/??sample/client.js&rev=initial'
  const manifest = { plugins: [{ id }], modules: [{ id, rev: 'initial', url, initialUrl: url, external: [], inject: [] }] }
  const target = { mode: 'queue', pendingQueue: [] }
  const requests = []
  const modules = new ClientModuleSystem({
    manifest, staticModules: {}, registrationTarget: target, bootstrapModule: { id: 'seed', exports: {} },
    async loadBundle(url) {
      const rev = url.split('rev=').at(-1)
      requests.push(rev)
      if (rev === 'missing') throw Error('offline')
      if (url.includes('client.part.js')) target.load({ id, chunk: 'client.part.js', factory: () => rev })
      else target.load({ id, factory: require => ({ rev, part: () => require.async('./client.part.js') }) })
    },
  })
  const entry = {
    async refresh() {
      const { rev } = await modules.import(id)
      if (rev === 'broken') throw Error('activation failed')
      this.fiber = { state: 2, runtime: null, provisions: [], await() {} }
    },
  }
  await modules.entries.start({
    ctx: { effect() {} }, ensureId: () => id, create: () => entry.refresh(), resolve: () => entry, await() {},
  }, manifest)
  const original = await modules.import(id)
  assert.equal(await original.part(), 'initial')
  await assert.rejects(modules.entries.reload(id, 'missing'), /offline/)
  assert.equal(await modules.import(id), original)
  await assert.rejects(modules.entries.reload(id, 'broken'), /activation failed/)
  assert.equal(await (await modules.import(id)).part(), 'initial')
  assert.equal(requests.filter(rev => rev === 'initial').length, 2)
  await modules.entries.reload(id, 'fixed')
  assert.equal(await (await modules.import(id)).part(), 'fixed')
  assert.deepEqual(modules.entries.state.getSnapshot().failures, [])
})
