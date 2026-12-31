// Anchor: Docs/architecture/HOST-INTEGRATION.md#web-calling-local-agent
// Anchor: Docs/architecture/HOST-INTEGRATION.md#bundled-ag-ui-adapter
import assert from 'node:assert/strict'
import test from 'node:test'
import { pickerModels } from '../packages/dsh-web/bridge/modelCatalog.js'

test('hashed Cursor route IDs still mark a recommended subset from display-name families', () => {
  const rows = [
    { provider: 'cursor', externalProtocol: 'acp', model: 'local-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA', modelName: 'grok-4.7', picked: true },
    { provider: 'cursor', externalProtocol: 'acp', model: 'local-BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB', modelName: 'gpt-5.2', picked: true },
    { provider: 'cursor', externalProtocol: 'acp', model: 'local-CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC', modelName: 'deepseek-v41-flash-1017', picked: true },
    { provider: 'cursor', externalProtocol: 'acp', model: 'local-DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD', modelName: 'gemini-4-neon', picked: true },
  ]
  const models = pickerModels(rows)
  const recommended = models.filter(model => model.recommended === true)
  assert.ok(recommended.length > 0)
  assert.ok(recommended.length < models.length)
  assert.equal(models.find(model => model.name === 'gpt-5.2')?.recommended, false)
  assert.equal(models.find(model => model.name === 'deepseek-v41-flash-1017')?.recommended, false)
})

test('a product agent default does not make the picker hide other routes', () => {
  const rows = Array.from({ length: 22 }, (_, i) => ({ provider: 'fixture-agent', externalProtocol: 'ag-ui',
    externalRoute: `route-${i}`, model: `model-${i}`, picked: i === 0 }))
  const models = pickerModels(rows)
  assert.deepEqual(new Set(models.map(m => m.id)), new Set(rows.map(r => r.model)))
  assert.ok(models.every(m => !m.recommended))
})

test('adapter picker order and badge survive projection without hiding or merging equal names', () => {
  const rows = [
    { model: 'gpt-example', modelName: 'Same name', externalRoute: 'metered', picked: true, credits: 1.5, pickerOrder: 2 },
    { model: 'deepseek-example', modelName: 'Other name', externalRoute: 'other', credits: 1, pickerOrder: 1 },
    { model: 'local-example', modelName: 'Same name', externalRoute: 'local', accessBadge: 'Local', pickerOrder: 0 },
  ]
  const models = pickerModels(rows)
  assert.deepEqual(models.map(m => m.id), [rows[2].model, rows[1].model, rows[0].model])
  const sameName = models.filter(m => m.name === 'Same name')
  assert.equal(sameName.length, 2)
  assert.equal(sameName[0].metadata.accessBadge, rows[2].accessBadge)
  assert.equal(sameName[1].metadata.accessBadge, undefined)
  assert.equal(sameName[1].metadata.credits, rows[0].credits)
  assert.ok(models.every(m => !m.recommended))
})
