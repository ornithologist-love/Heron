import { parseAddress, type AddressFailure } from './address.ts'
import type { BrowserCommand, BrowserFrame, NativeBrowserBridge } from './bridge.ts'

interface BrowserState extends BrowserFrame {
  addressError?: AddressFailure
}

/** A tab owns its native page across moving, hiding, and reattaching the viewport. */
export class BrowserPage {
  private readonly listeners = new Set<() => void>()
  private state: BrowserState
  private tabTitle = ''
  private disposed = false
  private readonly unsubscribe: () => void

  constructor(
    readonly bridge: NativeBrowserBridge,
    readonly tabId: string,
    private initialUrl: string | undefined,
    onTitle: (title: string) => void,
  ) {
    this.state = { tabId, url: '', title: '', loading: false, canGoBack: false, canGoForward: false }
    this.unsubscribe = bridge.subscribe(frame => {
      if (this.disposed || frame.tabId !== tabId) return
      const target = parseAddress(frame.url, window.location.origin)
      const title = 'url' in target ? frame.title.trim() || target.url.hostname : this.state.title
      const url = 'url' in target ? target.url.href : this.state.url
      if (title !== this.tabTitle && !frame.loading && frame.error == null) {
        this.tabTitle = title
        onTitle(title)
      }
      this.publish({ ...frame, title, url, addressError: this.state.addressError })
    })
  }

  getSnapshot = (): BrowserState => this.state

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener)
    return () => { this.listeners.delete(listener) }
  }

  start(): void {
    if (this.initialUrl === undefined) return
    const url = this.initialUrl
    this.initialUrl = undefined
    this.navigate(url)
  }

  navigate(address: string): boolean {
    if (this.disposed) return false
    const result = parseAddress(address, window.location.origin)
    if ('error' in result) {
      this.publish({ ...this.state, addressError: result.error })
      return false
    }
    const url = result.url.href
    this.publish({ ...this.state, url, loading: true, error: null, addressError: undefined })
    this.bridge.send({ tabId: this.tabId, action: 'navigate', url })
    return true
  }

  command(action: Exclude<BrowserCommand['action'], 'layout' | 'navigate' | 'dispose'>): void {
    if (!this.disposed) this.bridge.send({ tabId: this.tabId, action })
  }

  dispose(): void {
    if (this.disposed) return
    this.disposed = true
    this.unsubscribe()
    this.bridge.send({ tabId: this.tabId, action: 'dispose' })
    this.listeners.clear()
  }

  private publish(state: BrowserState): void {
    this.state = state
    for (const listener of this.listeners) listener()
  }
}
