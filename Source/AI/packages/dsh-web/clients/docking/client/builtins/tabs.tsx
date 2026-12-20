/**
 * The built-in tab descriptors: the plugin registers its own pages
 * (editor / git — the unified changes tab / subagent / sidechat / terminal-bottom /
 * diff) through
 * the same {@link BetterSidebarService} external plugins use — eating its
 * own dogfood. The editor IS the files window (the old standalone explorer
 * merged into it).
 *
 * DSH 0.1.6-alpha.2 ships its own right-Sidebar terminal and browser tab
 * types, so this plugin contributes neither: the host's `terminal` kind owns
 * interactive shells outright, and the host's `browser` kind (delegated to
 * from the chat's http(s) links) owns embedded pages. See
 * docs/plans/2026-09-21-dsh-0.1.6-alpha.2-adaptation.md.
 *
 * `terminal-bottom` (#774) is the one type that is NOT a host tab: it is the
 * plugin's own bottom workbench terminal, driving the host's session-scoped
 * terminal service through a self-drawn xterm. It declares `bottomOnly` so it
 * can never become a second right-Sidebar terminal capsule beside the host's
 * own. See docs/plans/2026-10-05-bottom-terminal-tab.md.
 */
import { IconCodeOutlineRegular, IconPanelLeftOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import {
  changesTabIcon, filesTabIcon, sidechatTabIcon, tasksTabIcon, terminalTabIcon,
} from './tab-icons.tsx'
import { t } from '../locales.ts'
import { openSidebarFile } from '../sidebar-file.ts'
import { EditorHost } from '../EditorHost.tsx'
import { OpenWithSettings } from '../open-with-settings.tsx'
import { CommitModelSettings } from '../changes/CommitModelSettings.tsx'
import { ChangesTab, opCountOf } from '../changes/ChangesTab.tsx'
import { DiffTab } from '../DiffTab.tsx'
import { SubagentView } from '../SubagentView.tsx'
import { NativeSidechatTab, sidechatThreadIdOf } from '../NativeSidechatTab.tsx'
import { LazyTerminalBottom } from '../terminal-lazy.tsx'
import { TerminalShellChip } from '../TerminalShellChip.tsx'
import { INSTANCE_FIELD, bottomTerminalContentId, closeBottomTerminal, webTerminals } from '../terminal-client.ts'
import { api } from '../api.ts'
import { sidechatTabsModeOf } from '../prefs.ts'
import { SIDECHAT_TABS_DEFAULT, SIDECHAT_TABS_SETTING } from '../../prefs-shared.ts'
import { allStateLeaves } from '../state.ts'
import type { Context } from '../../context-types.ts'
import type { TabDescriptor } from '../service.ts'

/**
 * A fresh, collision-resistant id for a tab minted at open time.
 *
 * `crypto.randomUUID` is restricted to secure contexts: a GUI served over
 * plain `http://` on a LAN address exposes `crypto` but no `randomUUID`,
 * and the unguarded calls used to take Side Chat and the bottom terminal down
 * entirely (#1166). `getRandomValues` carries no such restriction, so the
 * fallback keeps real entropy and only adds a base36 timestamp for
 * readability — the ids only have to stay unique within one tab strip.
 */
function freshId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID()
  }
  const random = new Uint32Array(2)
  if (typeof crypto !== 'undefined' && typeof crypto.getRandomValues === 'function') {
    crypto.getRandomValues(random)
  } else {
    // No Web Crypto at all: two draws still stagger ids minted together.
    random[0] = Math.floor(Math.random() * 0x1_0000_0000)
    random[1] = Math.floor(Math.random() * 0x1_0000_0000)
  }
  return `${Date.now().toString(36)}-${Array.from(random, part => part.toString(36)).join('-')}`
}

/** The 6 built-in tab descriptors (the host owns the right-Sidebar terminal and browser). */
export function builtinTabs(ctx: Context): readonly TabDescriptor[] {
  const multipleSidechats = () => {
    const service = ctx.get?.('betterSidebar')
    return service !== undefined && sidechatTabsModeOf(service.getSnapshot().prefs) === 'multiple'
  }
  return [
    {
      id: 'editor',
      description: () => t('guideDescFiles'),
      // The single files window: an editor tab with no path IS the file
      // explorer (empty hint + docked tree); with a path it previews/edits
      // the file. Visible in the + menu in the explorer's old slot.
      title: () => t('files'),
      icon: filesTabIcon,
      order: 10,
      hidden: false,
      // Distinct resource tabs need distinct ids even when the caller omits
      // an id. The resource key keeps the file tree home and each path single.
      multiple: true,
      dedupeKey: (tab) => tab.path ?? 'files-home',
      surface: tab => tab.path ? 'content' : 'tool',
      // Declarative settings: the file-open behavior picker (in-place switch
      // vs per-path windows) renders as an iconed select row under the
      // editor card's gear in the Side card settings page; the exclude-pattern
      // rows (VS Code files.exclude style) sit below it, and the "open with"
      // configuration (SSH host + custom editors) is the custom panel BELOW
      // those rows — the settings seam renders rows first, custom panel after.
      // The workspace-fence switch is GONE: there is no containment to toggle.
      settings: {
        toggles: [{
          key: 'editorExplorer',
          type: 'select',
          title: () => t('editorExplorer'),
          desc: () => t('editorExplorerDesc'),
          options: [
            {
              value: true,
              icon: (size: number) => <IconPanelLeftOutlineRegular size={size} />,
              title: () => t('editorExplorerMerged'),
              desc: () => t('editorExplorerMergedDesc'),
            },
            {
              value: false,
              icon: (size: number) => <IconCodeOutlineRegular size={size} />,
              title: () => t('editorExplorerSplit'),
              desc: () => t('editorExplorerSplitDesc'),
            },
          ],
        }, {
          key: 'explorerExclude',
          type: 'patterns',
          title: () => t('explorerExclude'),
          desc: () => t('explorerExcludeDesc'),
          patternsPlaceholder: t('explorerExcludePlaceholder'),
        }],
        // Plugin-owned rows (values live in `pluginSettings['editor']`): the
        // plugin's own open-with targets are shown only when the host reports
        // no local application, unless the user asks for both side by side.
        pluginToggles: [{
          key: 'openWithPluginTargets',
          title: () => t('settingsOpenWithPluginTitle'),
          desc: () => t('settingsOpenWithPluginDesc'),
        }],
        render: ({ pluginSettings, updatePluginSetting }) => (
          <OpenWithSettings pluginSettings={pluginSettings} updatePluginSetting={updatePluginSetting} />
        ),
      },
      component: ({ ctx, store, scope, tab, visible, expanded, revealed, onToggleDir, onReferenceFile }) => (
        <EditorHost
          ctx={ctx}
          store={store}
          scope={scope}
          tab={tab}
          visible={visible}
          expanded={expanded ?? []}
          revealed={revealed ?? []}
          onToggleDir={onToggleDir ?? (() => { /* no-op */ })}
          onReferenceFile={onReferenceFile ?? (() => { /* no-op */ })}
        />
      ),
    },
    {
      // The unified changes tab (id kept as 'git' so persisted layouts keep
      // resolving): the Git lens is the former source-control panel; the
      // session lens is the former file-trace tab (PR #471). Both preview
      // through one shared diff stack. The badge reads the op-count cache
      // the tab's event poll publishes (the client ctx exposes no event
      // log, and the git status needs a fetch — both stay out of the badge).
      id: 'git',
      title: () => t('changes'),
      description: () => t('guideDescGit'),
      icon: changesTabIcon,
      order: 20,
      single: true,
      // Custom settings panel (not a declarative toggle row): the pinned
      // commit-message model is picked from the DISCOVERED catalog, so the
      // option list only exists at render time.
      settings: {
        render: CommitModelSettings,
      },
      badge: (_ctx, scope) => {
        const count = opCountOf(scope.sessionId)
        return count === undefined || count === 0 ? null : count
      },
      component: ({ ctx, store, scope, tab, visible, onOpenDiff }) => (
        <ChangesTab
          ctx={ctx}
          store={store}
          scope={scope}
          tab={tab}
          visible={visible}
          onOpenFile={(path) => { openSidebarFile(ctx, scope.sessionId, path, { cwd: scope.cwd }) }}
          onOpenDiff={onOpenDiff}
        />
      ),
    },
    {
      id: 'subagent',
      title: () => t('subagent'),
      description: () => t('guideDescSubagent'),
      icon: tasksTabIcon,
      order: 30,
      single: true,
      // Declarative settings: auto-open, default view, task folding, and the
      // jobs drawer switches share the existing Tasks card's settings gear.
      settings: {
        toggles: [{
          key: 'autoOpenSubagent',
          title: () => t('settingsSubagentTitle'),
          desc: () => t('settingsSubagentDesc'),
        }, {
          key: 'autoOpenJobs',
          title: () => t('settingsJobsTitle'),
          desc: () => t('settingsJobsDesc'),
        }, {
          key: 'tasksViewMode',
          type: 'select',
          title: () => t('settingsViewModeTitle'),
          desc: () => t('settingsViewModeDesc'),
          options: [
            {
              value: 'graph',
              title: () => t('settingsViewModeGraph'),
              desc: () => t('settingsViewModeGraphDesc'),
            },
            {
              value: 'tree',
              title: () => t('settingsViewModeTree'),
              desc: () => t('settingsViewModeTreeDesc'),
            },
          ],
        }, {
          key: 'tasksAutoFoldSettled',
          title: () => t('settingsTasksAutoFoldSettledTitle'),
          desc: () => t('settingsTasksAutoFoldSettledDesc'),
        }, {
          key: 'tasksAutoFoldBranches',
          title: () => t('settingsTasksAutoFoldBranchesTitle'),
          desc: () => t('settingsTasksAutoFoldBranchesDesc'),
        }, {
          key: 'tasksAutoFoldIdle',
          title: () => t('settingsTasksAutoFoldIdleTitle'),
          desc: () => t('settingsTasksAutoFoldIdleDesc'),
        }, {
          key: 'jobsAutoCollapse',
          title: () => t('settingsJobsAutoCollapseTitle'),
          desc: () => t('settingsJobsAutoCollapseDesc'),
        }],
      },
      component: ({ ctx, store, scope, visible, onSubagentJump }) => (
        <SubagentView
          sessionId={scope.sessionId}
          ctx={ctx}
          store={store}
          active={visible}
          onOpenChild={(address) => { onSubagentJump?.(address.childSessionId) }}
        />
      ),
    },
    {
      id: 'sidechat',
      multiple: multipleSidechats,
      title: () => t('sideChat'),
      description: () => t('guideDescSidechat'),
      icon: sidechatTabIcon,
      order: 35,
      createTab: (state) => {
        if (!multipleSidechats()) {
          const existing = allStateLeaves(state).flatMap(leaf => leaf.tabs).find(tab => tab.type === 'sidechat')
          if (existing !== undefined) return { tab: existing }
        }
        return {
          tab: {
            id: `sidechat:new-${freshId()}`,
            type: 'sidechat',
            title: t('sideChatUntitled'),
            meta: { autoCreate: true },
          },
        }
      },
      dedupeKey: sidechatThreadIdOf,
      onClose: (tab) => {
        const threadId = sidechatThreadIdOf(tab)
        // Release the agent originally created by sidechat.start. Keep its history selectable.
        if (threadId !== undefined) void api.sidechatDispose(threadId).catch(() => {})
      },
      settings: {
        pluginToggles: [{
          key: SIDECHAT_TABS_SETTING,
          type: 'select',
          defaultValue: SIDECHAT_TABS_DEFAULT,
          title: () => t('settingsSidechatTabsTitle'),
          desc: () => t('settingsSidechatTabsDesc'),
          options: [
            {
              value: 'single',
              title: () => t('settingsSidechatTabsSingle'),
              desc: () => t('settingsSidechatTabsSingleDesc'),
            },
            {
              value: 'multiple',
              title: () => t('settingsSidechatTabsMultiple'),
              desc: () => t('settingsSidechatTabsMultipleDesc'),
            },
          ],
        }],
      },
      component: NativeSidechatTab,
    },
    {
      // Session-scoped xterm terminal driven by the host's terminal service
      // (src/client/terminal-client.ts). Registered as a regular `content` tab
      // so it opens in the Center Canvas (auto-splitting beside the conversation
      // and supporting left/right splits, drag-docking, and independent tabs)
      // without occupying a slot in the Right Inspector. Keeps the legacy
      // `terminal-bottom` type id so persisted layouts and host bindings keep
      // working seamlessly.
      id: 'terminal-bottom',
      surface: 'content',
      title: () => t('terminal'),
      description: () => ctx.get?.('terminalAccess')?.blocked(ctx.get('betterSidebar')?.getSnapshot().sessionId) ?? t('guideDescTerminal'),
      icon: terminalTabIcon,
      // Below the four host-facing pages (10..35) and above the hidden diff
      // tab: the terminal is a secondary tool, but a visible menu row.
      order: 40,
      multiple: true,
      // Multiple terminals per session workbench: each open mints its own
      // independent tab (unique id + `meta.terminalInstance`), so two tabs
      // never share one host process (terminal-client.ts keys the host binding
      // by instance+run).
      createTab: (state, seed) => {
        const instance = freshId()
        const baseTitle = seed?.title !== undefined && seed.title.trim() !== '' ? seed.title : t('terminal')
        const existingTitles = new Set(
          allStateLeaves(state).flatMap(leaf => leaf.tabs)
            .filter(candidate => candidate.type === 'terminal-bottom')
            .map(candidate => candidate.title),
        )
        let title = baseTitle
        if (existingTitles.has(title)) {
          let index = 2
          while (existingTitles.has(`${baseTitle} ${index}`)) index += 1
          title = `${baseTitle} ${index}`
        }
        ctx.get?.('terminalAccess')?.request(ctx.get('betterSidebar')?.getSnapshot().sessionId, bottomTerminalContentId(0, instance))
        return { tab: {
          id: `terminal-bottom:${freshId()}`,
          type: 'terminal-bottom',
          title,
          meta: { [INSTANCE_FIELD]: instance },
        } }
      },
      // The service is probed, never injected (it is absent on deployments
      // without the host terminal controller): a missing service shows a
      // disabled menu row instead of a terminal that cannot start.
      available: (ctx, scope) => webTerminals(ctx) !== undefined && !ctx.get('terminalAccess')?.blocked(scope.sessionId),
      rightActions: (ctx, scope, _state, tab, paneId) => (
        <TerminalShellChip ctx={ctx} scope={scope} tab={tab} paneId={paneId} />
      ),
      component: LazyTerminalBottom,
      // Unmounting the view deliberately leaves the shell running (the host's
      // "a view survives DOM unmount" contract, and what makes a reload
      // reattach), so closing the TAB is the only thing that ends the process
      // — without it every closed bottom terminal would hold one of the host's
      // per-session terminal slots forever.
      onClose: (tab, scope) => {
        // Every close path resolves a scope (the type makes it required), so
        // this guard should be unreachable. It returns instead of substituting
        // `''` for a missing one because an empty session id is the ONE option
        // that is worse than doing nothing: the host would look the terminal up
        // in a session that does not exist, no-op, and leave the shell running
        // — invisibly holding a per-session terminal slot for the page's life.
        const sessionId: string | undefined = scope?.sessionId
        if (sessionId === undefined || sessionId === '') return
        closeBottomTerminal(ctx, tab, sessionId)
      },
    },
    {
      id: 'diff',
      surface: 'content',
      title: () => t('changes'),
      icon: changesTabIcon,
      order: -1,
      hidden: true,
      dedupeKey: (tab) => tab.id,
      component: ({ scope, tab }) => (
        tab.diff === undefined ? null
          : <DiffTab scope={scope} diff={tab.diff} />
      ),
    },
  ]
}
