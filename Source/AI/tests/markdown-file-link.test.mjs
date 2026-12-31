// Anchor: Docs/architecture/ARCHITECTURE.md#workspace-file-menu
import assert from 'node:assert/strict'
import test from 'node:test'
import { parseFileLink } from '../packages/dsh-web/shell-src/ui-primitives/markdown/file-link.ts'

test('local file URLs become workspace references, not external navigation', () => {
  assert.deepEqual(parseFileLink('file:///E:/Repo/My%20Folder/%E5%9B%BE.png#L12'), { path: 'E:/Repo/My Folder/图.png', line: 12 })
  assert.deepEqual(parseFileLink('file://localhost/home/sample/notes.md'), { path: '/home/sample/notes.md' })
  assert.deepEqual(parseFileLink('Binaries/example.exe'), { path: 'Binaries/example.exe' })
  for (const link of ['file://server/share/file.png', 'file:relative.png', 'file:////server/share/file.png',
    'file:///E:/bad%2Fpath.png', 'file:///E:/bad%00path.png', 'file:///E:/bad%.png', 'https://example.test/file.png']) {
    assert.equal(parseFileLink(link), undefined, link)
  }
})
