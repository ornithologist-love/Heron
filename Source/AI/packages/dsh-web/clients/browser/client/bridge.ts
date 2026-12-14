export interface BrowserBounds {
  readonly x: number
  readonly y: number
  readonly width: number
  readonly height: number
  readonly dpr: number
}

export type BrowserCommand = { readonly tabId: string } & (
  | { readonly action: 'layout'; readonly visible: boolean; readonly bounds?: BrowserBounds }
  | { readonly action: 'navigate'; readonly url: string }
  | { readonly action: 'goBack' | 'goForward' | 'reload' | 'stop' | 'dispose' }
)

export interface BrowserFrame {
  readonly tabId: string
  readonly url: string
  readonly title: string
  readonly loading: boolean
  readonly canGoBack: boolean
  readonly canGoForward: boolean
  readonly error?: { readonly code: number; readonly description: string } | null
}

export interface NativeBrowserBridge {
  send(command: BrowserCommand): void
  subscribe(listener: (state: BrowserFrame) => void): () => void
}

export function nativeBrowserBridge(): NativeBrowserBridge | undefined {
  const { dshDesktop } = globalThis as typeof globalThis & {
    dshDesktop?: { readonly protocolVersion?: number; readonly nativeBrowser?: NativeBrowserBridge }
  }
  const bridge = dshDesktop?.nativeBrowser
  if (dshDesktop?.protocolVersion === 1 && typeof bridge?.send === 'function' && typeof bridge?.subscribe === 'function') return bridge
}
