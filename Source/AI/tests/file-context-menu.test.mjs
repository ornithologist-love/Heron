// Anchor: Docs/architecture/ARCHITECTURE.md#workspace-file-menu
import assert from 'node:assert/strict'
import path from 'node:path'
import test from 'node:test'
import { build } from 'esbuild'
import aliases from '../packages/dsh-web/aliases.json' with { type: 'json' }

const root = path.join(import.meta.dirname, '../packages/dsh-web')

async function loadMenus() {
  const result = await build({
    stdin: {
      contents: `export { registerFileMenus } from './clients/client-ui-file-actions/client/context-menus.tsx'
        export { MenuRegistry } from './clients/client-ui-context-menu/client/registry.ts'`,
      resolveDir: root,
    },
    alias: Object.fromEntries(Object.entries(aliases).map(([name, file]) => [name, path.join(root, file)])),
    bundle: true, format: 'esm', write: false, jsx: 'automatic',
    plugins: [{ name: 'clipboard-only', setup(builder) {
      builder.onResolve({ filter: /^@deepseek-ai\/dsh-client-ui-primitives$/ }, () => ({
        path: path.join(root, 'shell-src/ui-primitives/clipboard.ts'),
      }))
    } }],
  })
  return import('data:text/javascript;base64,' + Buffer.from(result.outputFiles[0].contents).toString('base64'))
}

test('file menu surfaces the exact copyable path without exposing unsupported host actions', async t => {
  const { registerFileMenus, MenuRegistry } = await loadMenus()
  const clipboard = [], revealed = [], saved = []
  const previous = Object.getOwnPropertyDescriptor(globalThis.navigator, 'clipboard')
  Object.defineProperty(globalThis.navigator, 'clipboard', {
    configurable: true, value: { async writeText(value) { clipboard.push(value) } },
  })
  globalThis.document = { baseURI: 'http://127.0.0.1/', documentElement: { dataset: {} } }
  t.after(() => {
    delete globalThis.document
    if (previous) Object.defineProperty(globalThis.navigator, 'clipboard', previous)
    else delete globalThis.navigator.clipboard
  })
  const sessionId = 'fixture-session'
  const requested = 'dist/package.exe'
  const confirmed = 'C:\\Fixture Workspace\\dist\\package.exe'
  for (const { remoteWorkspace, absolutePath, canReveal, canSaveAs } of [
    { remoteWorkspace: false, absolutePath: confirmed, canReveal: true, canSaveAs: true },
    { remoteWorkspace: false, absolutePath: confirmed, canReveal: false, canSaveAs: false },
    { remoteWorkspace: false, absolutePath: undefined, canReveal: true, canSaveAs: false },
    { remoteWorkspace: true, absolutePath: undefined, canReveal: false, canSaveAs: false },
  ]) {
    const registry = new MenuRegistry(message => assert.fail(message))
    registerFileMenus({
      effect: run => run(),
      contextMenus: { register: contribution => registry.register(contribution), notify() {} },
      workspaceFileActions: {
        remoteWorkspace, canReveal: () => canReveal,
        async stat(id, path) {
          assert.equal(remoteWorkspace, false, 'must not query restricted remote file metadata')
          assert.deepEqual([id, path], [sessionId, requested])
          return absolutePath
        },
        async download() { assert.fail('the save adapter owns the actual transfer') },
        async reveal(id, path) { revealed.push([id, path]) },
      },
    }, { canSaveAs, async save(source, mode) { saved.push([source.name, mode]); return { status: 'requested' } } }, key => key)
    const open = async () => {
      const menu = registry.resolve({ kind: 'file', value: { sessionId, path: requested } })
      await menu.ready
      return menu
    }
    const menu = await open()
    const actions = new Map(menu.source.getSnapshot().map(row => [row.label, row]))
    const pathValue = absolutePath ?? requested
    const title = remoteWorkspace ? 'path.remote' : absolutePath ? 'path.file' : 'path.reference'
    assert.equal(actions.get(title)?.headingValue, pathValue)
    menu.select(actions.get(title).id)
    menu.select(actions.get('path.copy').id)
    assert.equal(clipboard.at(-1), pathValue, 'selecting the heading must not consume the menu')
    assert.equal(actions.has('menu.reveal'), canReveal && absolutePath !== undefined)
    if (actions.has('menu.reveal')) {
      (await open()).select(actions.get('menu.reveal').id)
      assert.deepEqual(revealed.at(-1), [sessionId, confirmed])
    }
    assert.equal(actions.has('menu.saveAs'), canSaveAs)
    const download = actions.get('menu.download')
    assert.equal(download?.disabled, absolutePath === undefined)
    const previousSaves = saved.length
    const downloadMenu = await open()
    downloadMenu.select(download.id)
    if (absolutePath) assert.deepEqual(saved.at(-1), ['package.exe', 'download'])
    else {
      assert.ok(download.disabledReason)
      assert.equal(saved.length, previousSaves)
    }
    registry.dispose()
  }
})
