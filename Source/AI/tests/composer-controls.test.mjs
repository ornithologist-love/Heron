// Anchor: Docs/architecture/extensions.md#local-agent
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import test from 'node:test'
import vm from 'node:vm'
import React from 'react'
import { renderToStaticMarkup } from 'react-dom/server'

async function composer() {
  const source = await fs.readFile(new URL('../packages/dsh-web/clients/toolbar/client.js', import.meta.url), 'utf8')
  let toolbar
  const modules = {
    react: { ...React, useLayoutEffect() {} },
    // Placement is exercised by the host; this checks the control composition before layout effects.
    'react-dom': { createPortal: children => children },
    '@deepseek-ai/dsh-client-ui-primitives': {
      Menu: ({ anchor }) => anchor,
      IconChevronDownOutlineRegular: () => null,
    },
  }
  const loader = { load({ factory }) { toolbar = factory(name => modules[name]) } }
  vm.runInNewContext(source, {
    window: { innerWidth: 1200, __ModuleLoader__: loader },
    document: { createElement: () => ({ style: {} }) },
  })
  return toolbar.NativeComposerToolbar
}

test('uninitialized optional session controls leave the native composer controls renderable', async () => {
  const Composer = await composer()
  for (const controls of [
    {},
    { optionsSessionId: 'isolated-draft' },
    { optionsSessionId: 'isolated-draft', directory: {
      subscribe: () => () => {}, getSnapshot: () => ({ current: { provider: 'isolated-provider', model: 'isolated-model' } }),
    } },
  ]) {
    const html = renderToStaticMarkup(React.createElement(Composer, {
      ...controls,
      permission: React.createElement('button', { 'data-fixture-control': 'permission' }),
      model: React.createElement('button', { 'data-fixture-control': 'model' }),
      submit: React.createElement('button', { 'data-fixture-control': 'submit' }),
    }))
    for (const control of ['permission', 'model', 'submit']) assert.ok(html.includes(`data-fixture-control="${control}"`))
  }
})
