// Anchor: Docs/architecture/HOST-INTEGRATION.md#h6-multi-window-and-lifecycle
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { isHostedDesktop, isNativeDock, isTabView, isSessionView } from '../packages/dsh-web/bridge/view-mode.js'

test('desktop dock and tab hashes stay distinct from hosted, session, and remote pages', () => {
  assert.equal(isNativeDock({ hash: '#heron-ai-view=dock' }), true)
  assert.equal(isTabView({ hash: '#heron-ai-view=tab' }), true)
  assert.equal(isHostedDesktop({ hash: '#heron-ai-view=dock' }), true)
  assert.equal(isHostedDesktop({ hash: '#heron-ai-view=tab' }), true)
  assert.equal(isHostedDesktop({ hash: '#heron-ai-view=hosted' }), true)
  assert.equal(isNativeDock({ hash: '#heron-ai-view=hosted' }), false)
  assert.equal(isSessionView({ hash: '#heron-ai-view=session', search: '' }), true)
  assert.equal(isHostedDesktop({ hash: '', search: '' }), false)
})
