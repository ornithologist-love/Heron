import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import { runInNewContext } from 'node:vm'

const script = readFileSync(new URL('../Facade/HeronAI.Facade/AINativeBrowserBridge.js', import.meta.url), 'utf8')
const origin = 'http://127.0.0.1:52345'

function load(originOfDocument, isTop) {
  const sent = []
  const listeners = new Set()
  const window = { location: { origin: originOfDocument }, addEventListener() {}, chrome: { webview: {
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

test('the top-level close channel keeps the guest identity separate from browser state', () => {
  const { desktop, dispatch } = load(origin, true)
  const requests = []
  const states = []
  desktop.nativeBrowser.subscribe(state => states.push(state))
  const remove = desktop.nativeBrowser.subscribeCloseTab(guestId => requests.push(guestId))
  const close = { event: 'heron-ai-close-tab', version: 1, guestId: 'browser:fixture' }
  dispatch({ ...close, event: 'unknown' })
  dispatch({ ...close, version: 2 })
  dispatch({ ...close, guestId: undefined })
  dispatch({ ...close, guestId: '' })
  dispatch(close)
  dispatch({ ...close, guestId: null })
  remove()
  dispatch(close)
  assert.deepEqual(requests, [close.guestId, null])
  assert.deepEqual(states, [])
})
