// Anchor: Docs/architecture/extensions.md
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { enabledProductPackages } from '../runtime/product-profile.mjs'
import { composeIntegrations, assertUniqueCompositionRows } from '../runtime/integrations.mjs'

async function withContributions(values, run) {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'heron-contributions-'))
  const previous = new Map(enabledProductPackages)
  enabledProductPackages.clear()
  try {
    for (const [index, value] of values.entries()) {
      const id = 'fixture-contributor-' + index
      const directory = path.join(root, id)
      await fs.mkdir(directory)
      await fs.writeFile(path.join(directory, 'integration.mjs'), `export function compose() { return ${JSON.stringify(value)} }`)
      enabledProductPackages.set(id, { root: directory, manifest: { heronAi: { integration: './integration.mjs' } } })
    }
    await run()
  } finally {
    enabledProductPackages.clear()
    for (const [id, value] of previous) enabledProductPackages.set(id, value)
    await fs.rm(root, { recursive: true, force: true })
  }
}

test('independent contributions merge without changing their identity', async () => {
  const values = [
    { rows: [{ id: 'alpha-row', name: 'alpha-module' }], providerSignIn: { alpha: { label: 'A' } } },
    { rows: [{ id: 'beta-row', name: 'beta-module' }], providerSignIn: { beta: { label: 'B' } } },
  ]
  await withContributions(values, async () => {
    const merged = await composeIntegrations({})
    assert.deepEqual(merged.rows, values.flatMap(value => value.rows))
    assert.deepEqual(merged.providerSignIn, Object.assign({}, ...values.map(value => value.providerSignIn)))
  })
})

test('duplicate contribution identities fail with both owners instead of overriding', async () => {
  for (const contribution of [
    { rows: [{ id: 'shared', name: 'fixture-module' }] },
    { brands: [{ id: 'shared', file: 'fixture.svg' }] },
    { skillSections: [{ id: 'shared', title: 'Fixture' }] },
    { providerSignIn: { shared: { label: 'Fixture' } } },
  ]) {
    await withContributions([contribution, contribution], async () => {
      await assert.rejects(composeIntegrations({}), /Conflicting .*shared.*fixture-contributor-0 and fixture-contributor-1/)
    })
  }
})

test('product and host rows share one identity namespace while module reuse is valid', () => {
  const row = { id: 'fixture-row', name: 'fixture-module' }
  assert.doesNotThrow(() => assertUniqueCompositionRows([row, { ...row, id: 'other-row' }]))
  assert.throws(() => assertUniqueCompositionRows([row, { ...row, name: 'other-module' }]), /Duplicate composition row.*fixture-row.*fixture-module.*other-module/)
})

import { bundledPluginSelection, PRODUCT_BUNDLES } from '../runtime/bundled-plugins.mjs'

test('a new payload default is selected once and preserves a later disable', () => {
  assert.ok(PRODUCT_BUNDLES.includes('dsh-google-connector'))
  const shipped = ['fixture-bundle']
  const initial = bundledPluginSelection({}, shipped)
  assert.ok(initial.bundles.includes('dsh-google-connector'))
  assert.ok(initial.bundles.includes(shipped[0]))

  const disabledProfile = {
    dsh: { profile: { bundles: initial.bundles.filter(name => name !== shipped[0]) } },
    heronAi: initial.metadata,
  }
  const next = bundledPluginSelection(disabledProfile, shipped)
  assert.deepEqual(next.bundles, disabledProfile.dsh.profile.bundles)
})
