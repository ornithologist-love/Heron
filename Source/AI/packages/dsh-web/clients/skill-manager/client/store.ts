/** View data for the managed skill catalog. */
/** One catalog row from the managed catalog. */
export interface SkillManagerEntry {
  /** Kebab-case skill identifier. */
  name: string
  /** Short routing description. */
  description: string
  /** Optional extra routing guidance. */
  whenToUse?: string
  /** Grouping bucket: system / user / project / custom / plugin. */
  tier: 'system' | 'user' | 'project' | 'custom' | 'plugin'
  /** Whether the row is read-only (system skills are never editable). */
  readOnly: boolean
  /** Provider that owns this winning skill body. */
  provider: string
  /** Whether the model catalog lists it (false = user-only invocation). */
  modelInvocable: boolean
  /** Whether the user may invoke it explicitly (e.g. `/name`). */
  userInvocable: boolean
  /** Whether this filesystem skill is disabled (hidden under `.system/`). */
  disabled?: boolean
}

/** One project skill grouped under its workspace. */
export interface WorkspaceSkillGroup {
  /** Workspace display title. */
  title: string
  /** Durable workspace id, when known. */
  id?: string
  /** The workspace root directory (import target). */
  path: string
  /** The project skills owned by this workspace (empty for blank workspaces). */
  skills: SkillManagerEntry[]
}

/** One preset-provided skill grouped under its owning preset. */
export interface PresetSkillGroup {
  /** Preset id. */
  id: string
  /** The custom-source skills this preset provides. */
  skills: SkillManagerEntry[]
}

/** One plugin-provided skill grouped under its owning provider. */
export interface PluginSkillGroup {
  /** Provider id (e.g. `aegis-method-pack`). */
  provider: string
  /** The bundled-source skills this plugin provider contributes. */
  skills: SkillManagerEntry[]
}

export interface SkillManagerState {
  byTier: {
    system: SkillManagerEntry[]
    user: SkillManagerEntry[]
    project: SkillManagerEntry[]
    custom: SkillManagerEntry[]
    plugin: SkillManagerEntry[]
  }
  /** Project skills grouped by workspace, in first-seen workspace order. */
  projectGroups: WorkspaceSkillGroup[]
  /** Preset-provided skills grouped by preset, in first-seen preset order. */
  presetGroups: PresetSkillGroup[]
  /** Plugin-provided skills grouped by provider, in first-seen provider order. */
  pluginGroups: PluginSkillGroup[]
  loading: boolean
  error: string | null
  complete: boolean
}

export const initialSkillCatalog: SkillManagerState = {
  byTier: { system: [], user: [], project: [], custom: [], plugin: [] },
  projectGroups: [],
  presetGroups: [],
  pluginGroups: [],
  loading: false,
  error: null,
  complete: true,
}

/** Bucket rows into their tiers. */
export function groupByTier(rows: readonly SkillManagerEntry[]): SkillManagerState['byTier'] {
  const byTier: SkillManagerState['byTier'] = { system: [], user: [], project: [], custom: [], plugin: [] }
  for (const row of rows) byTier[row.tier].push(row)
  return byTier
}

/** Group plugin-provided (bundled, non-system provider) rows by their owning provider, in first-seen order. */
export function groupByProvider(rows: readonly SkillManagerEntry[]): PluginSkillGroup[] {
  const groups: PluginSkillGroup[] = []
  const index = new Map<string, PluginSkillGroup>()
  for (const row of rows) {
    if (row.tier !== 'plugin') continue
    const provider = row.provider
    let group = index.get(provider)
    if (group === undefined) {
      group = { provider, skills: [] }
      index.set(provider, group)
      groups.push(group)
    }
    group.skills.push(row)
  }
  return groups
}
