/** JSON state available as `tab.meta` in a registered sidebar tab. */
export type HostTabParams = null | boolean | number | string | HostTabParams[] | { [key: string]: HostTabParams }

export interface HostTabOpen {
  /** The id passed to the client-side `registerTab`. */
  type: string
  path?: string
  title?: string
  params?: HostTabParams
  /** Defaults to true. False updates or places the tab without revealing it. */
  focus?: boolean
}

export interface HostOpenReceipt {
  id: string
  /** Whether an attached sidebar was sent the request immediately. */
  delivered: boolean
}

/** Host-side Cordis service. Use the initiating tool's session id. */
export interface BetterSidebarHost {
  openTab(sessionId: string, tab: HostTabOpen): HostOpenReceipt
  openFile(sessionId: string, path: string, title?: string): HostOpenReceipt
  openFolder(sessionId: string, path: string, title?: string): HostOpenReceipt
  openUrl(sessionId: string, url: string, title?: string): HostOpenReceipt
}
