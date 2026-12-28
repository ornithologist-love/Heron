/** Type-only boundary for the tab services and body/title slots provided by docking. */
import type { Branded } from '@deepseek-ai/dsh-brand'
import type { ShortcutCatalogEntry, ShortcutCommandId } from '@deepseek-ai/dsh-client-shortcuts/client'
import type { SnapshotStore } from '@deepseek-ai/dsh-client-store'
import type { PaneId, TabId, TabRecord } from '@deepseek-ai/dsh-client-ui-dockkit'
import type { IconProps } from '@deepseek-ai/dsh-client-ui-primitives'
import type { SlotHookFactory } from '@deepseek-ai/dsh-client-ui-slots'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { ComponentType } from 'react'
import type { SidebarRight } from './sidebar-right.ts'
import type { SidebarRightTabs } from './sidebar-right-tabs.ts'
import type { SidebarRightNavigationParams, SidebarRightResourceParams, SidebarRightTabParamsFor } from './sidebar-right-params.ts'

export type { FloatRect, PaneId, TabId, TabRecord } from '@deepseek-ai/dsh-client-ui-dockkit'
export type { SidebarRightNavigationParams } from './sidebar-right-params.ts'

declare module '@deepseek-ai/cordis' {
  interface Context {
    sidebarRight: SidebarRight
    sidebarRightTabs: SidebarRightTabs
  }
}

type TabSlot = {
  kind: 'keyed'
  scope: 'session'
  hookContext: UseSidebarRightTabInfo
  inject: { hooks: { tabInfo: SlotHookFactory<'sidebar.right.pane.tab', UseSidebarRightTabInfo> } }
}

declare module '@deepseek-ai/dsh-client-ui-slots' {
  interface SlotMap {
    /** Body and optional title, keyed by the registered tab definition ID. */
    'sidebar.right.pane.tab': TabSlot
    'sidebar.right.pane.tab.title': TabSlot
  }
}

export type SidebarRightTabPriority = 'extension' | 'builtin' | 'fallback'

interface SidebarRightGuideEntry {
  readonly id: string
  readonly order: number
  readonly title: () => string
  readonly commandId?: ShortcutCommandId
  readonly description?: () => string
  readonly icon?: ComponentType<IconProps>
}

export interface SidebarRightGuideBox extends SidebarRightGuideEntry {
  readonly providerId: string
  readonly kind: string
}

export interface SidebarRightTabDefinition {
  readonly id: string
  readonly kind: string
  readonly multiple?: boolean
  readonly keepMounted?: boolean
  /** Whole-address patterns contain ':'; others match the resource pathname. */
  readonly patterns?: readonly string[]
  readonly priority?: SidebarRightTabPriority
  readonly canOpen?: (address: string) => boolean
  readonly title: (address: string) => string
  readonly guide?: readonly SidebarRightGuideEntry[]
}

export type SidebarRightTabClaim = Pick<TabRecord, 'kind' | 'contentId' | 'title'>

export interface SidebarRightPlacement {
  readonly paneId?: PaneId
  readonly preferNewPane?: boolean
  readonly replaceTab?: TabId
  readonly revealIfOpened?: boolean
}

type SidebarRightDestination = 'sidebar' | 'float'

export interface SidebarRightOpenResourceOptions extends SidebarRightPlacement {
  readonly kind?: string
  readonly params?: SidebarRightResourceParams
  readonly destination?: SidebarRightDestination
}

export interface SidebarRightOpenTabOptions<K extends string = string> extends SidebarRightPlacement {
  readonly params?: SidebarRightTabParamsFor<K>
}

export interface SidebarRightOpenTab {
  readonly sessionId: SessionId
  readonly tabId: TabId
  readonly kind: string
  readonly contentId: string
}

export type SidebarRightCloseHandler = (sessionId: SessionId, tab: TabRecord) => void

export interface SidebarRightTarget {
  readonly sessionId: SessionId
  readonly paneId: PaneId
  readonly host: 'dock' | 'float'
  readonly tabId: TabId | undefined
  readonly occurrence: TabOccurrence | undefined
  readonly navigationRevision: number | undefined
}

export interface SidebarRightTabNavigation {
  readonly address: string
  readonly params: SidebarRightNavigationParams
  /** Advances even when the same address and parameters are reopened. */
  readonly revision: number
}

export type SidebarRightTabPlacement = Omit<SidebarRightPlacement, 'replaceTab'> & { readonly replaceTab?: boolean }

interface SidebarRightTabCommands {
  readonly refresh?: () => void
}

export interface SidebarRightTabActions {
  bindCommands(commands: SidebarRightTabCommands): () => void
  openResource(address: string, options?: SidebarRightTabPlacement & {
    readonly params?: SidebarRightResourceParams
    readonly destination?: SidebarRightDestination
  }): void
  openTab<K extends string>(kind: K, options?: SidebarRightTabPlacement & {
    readonly params?: SidebarRightTabParamsFor<K>
  }): void
  close(): void
}

export interface TabOccurrence {
  readonly id: Branded<'SidebarRightOccurrenceId'>
  readonly sessionId: SessionId
  readonly tabId: TabId
  /** Ends when the tab closes, not when its body is hidden. */
  readonly signal: AbortSignal
  readonly navigation: SnapshotStore<SidebarRightTabNavigation>
  readonly tabActions: SidebarRightTabActions
  readonly commands: SidebarRightTabCommands
}

export interface SidebarRightTabInfo {
  readonly sidebar: { readonly expanded: boolean; readonly fullscreen: boolean }
  readonly panel: { readonly id: PaneId; readonly isFloating: boolean }
  readonly tab: TabRecord & {
    readonly address: string
    readonly visible: boolean
    readonly refreshShortcut?: ShortcutCatalogEntry
    readonly navigation: SidebarRightTabNavigation
    readonly signal: AbortSignal
    readonly actions: SidebarRightTabActions
  }
}

export type UseSidebarRightTabInfo = () => SidebarRightTabInfo
