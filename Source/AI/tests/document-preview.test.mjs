// Anchor: Docs/architecture/dsh-customization.md#in-repo-components
import assert from 'node:assert/strict'
import test from 'node:test'
import { unviewableBinaryPath } from '../packages/dsh-web/clients/client-ui-sidebar-documentpreview/client/document/unviewable.ts'
import { planFirstMatch } from '../packages/dsh-web/clients/docking/client/editor-load.ts'

test('Word and PowerPoint without a dedicated renderer do not fall back to the text reader', () => {
  const code = { id: 'code', exts: [], fetchStrategy: 'fsRead' }
  const mediaUrl = () => assert.fail('binary fallback must not request a media URL')
  for (const ext of ['doc', 'docx', 'ppt', 'pptx']) {
    const path = `C:/Workspace/sample.${ext.toUpperCase()}`
    assert.equal(unviewableBinaryPath(path), true)
    assert.deepEqual(planFirstMatch(code, mediaUrl, path), { kind: 'binary' })
  }
  assert.equal(planFirstMatch(code, mediaUrl, 'README.md').kind, 'fetchFsRead')
  assert.equal(unviewableBinaryPath('sample.pdf'), false)
})
