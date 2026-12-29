/** Desktop host view modes encoded in the page hash. */
export function viewHash(locationLike = globalThis.location) {
  return locationLike?.hash ?? ''
}

export function isHostedDesktop(locationLike = globalThis.location) {
  const hash = viewHash(locationLike)
  return hash === '#heron-ai-view=hosted' || hash === '#heron-ai-view=dock' || hash === '#heron-ai-view=tab'
}

export function isNativeDock(locationLike = globalThis.location) {
  return viewHash(locationLike) === '#heron-ai-view=dock'
}

export function isTabView(locationLike = globalThis.location) {
  return viewHash(locationLike) === '#heron-ai-view=tab'
}

export function isSessionView(locationLike = globalThis.location) {
  const hash = viewHash(locationLike)
  const search = locationLike?.search ?? ''
  return hash === '#heron-ai-view=session' || new URLSearchParams(search).get('view') === 'session'
}
