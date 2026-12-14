// Anchor: Docs/architecture/extensions.md#工作区装饰
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { decorationTable, decorationValue } from '../index.mjs'

const png = 'data:image/png;base64,iVBORw0KGgo='

test('workspace decorations keep pins and PNG icons and drop empty entries', () => {
  assert.deepEqual(decorationTable({
    'local:ws-1': { pinned: true, icon: { kind: 'text', text: '工', color: '#2f9e64', src: png } },
    'external:host/a': { icon: { kind: 'emoji', emoji: '🚀', src: png } },
    'local:ws-2': { pinned: false },
  }), {
    'local:ws-1': { pinned: true, icon: { kind: 'text', text: '工', color: '#2f9e64', src: png } },
    'external:host/a': { icon: { kind: 'emoji', emoji: '🚀', src: png } },
  })
  assert.equal(decorationValue(null), undefined)
})

test('workspace decorations reject keys and icons outside the stored format', () => {
  assert.throws(() => decorationTable({ 'ws-1': { pinned: true } }), /标识无效/)
  assert.throws(() => decorationValue({ icon: { kind: 'image', src: 'https://example.com/a.png' } }), /PNG/)
  assert.throws(() => decorationValue({ icon: { kind: 'image', src: png + 'A'.repeat(262144) } }), /PNG/)
  assert.throws(() => decorationValue({ icon: { kind: 'text', text: '三个字', color: '#000000', src: png } }), /1 到 2 个字/)
})
