import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import { runInNewContext } from 'node:vm'

const script = readFileSync(new URL('../Facade/HeronAI.Facade/AiNativeBrowserBridge.js', import.meta.url), 'utf8')
const origin = 'http://127.0.0.1:52345'

function load(originOfDocument, isTop) {
  const sent = []
  const listeners = new Set()
  const window = { location: { origin: originOfDocument }, chrome: { webview: {
    postMessage: value => sent.push(value),
    addEventListener: (_name, listener) => listeners.add(listener),
    removeEventListener: (_name, listener) => listeners.delete(listener),
  } } }
  window.top = isTop ? window : {}
  const scope = { window }
  runInNewContext(`${script}(${JSON.stringify(origin)})`, scope)
  return { desktop: scope.dshDesktop, sent, dispatch: data => { for (const listener of listeners) listener({ data }) } }
}

// Anchor: Docs/architecture/HOST-INTEGRATION.md#h54-ade-原生-browser-tab
test('the native browser channel is installed only in the top-level application document', () => {
  assert.equal(load(origin, false).desktop, undefined)
  assert.equal(load('https://example.test', true).desktop, undefined)
  const { desktop, sent, dispatch } = load(origin, true)
  assert.equal(desktop.protocolVersion, 1)
  desktop.nativeBrowser.send({ tabId: 'guest', action: 'reload', version: 99 })
  assert.deepEqual(JSON.parse(JSON.stringify(sent)), [
    { tabId: 'guest', action: 'reload', event: 'dsh-native-browser-command', version: 1 },
  ])
  const received = []
  const remove = desktop.nativeBrowser.subscribe(state => received.push(state))
  const state = { event: 'dsh-native-browser-state', version: 1, tabId: 'guest' }
  dispatch({ ...state, version: 2 })
  dispatch(state)
  remove()
  dispatch(state)
  assert.deepEqual(received, [state])
})
