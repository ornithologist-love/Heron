import { modelBrand, sortModelsByFamily } from '../clients/providers/model-family.mjs'

// Choose family representatives and a few explicitly recommended models from the available Cursor routes.
// The bracketed configuration belongs to the opaque route, not the model family.
const cursorShortlist = [
  /^auto(?:-|$)/i,
  /^composer(?:-|$)/i,
  /^gpt(?:-|$)/i,
  /^gpt-6\.2-sol$/i,
  /^grok(?:-|$)/i,
  /^gemini(?:-|$)/i,
  /^gemini-4-hydrogen$/i,
]
const cursorBase = id => id.split('[', 1)[0]
const modelOrder = new Intl.Collator('en', { numeric: true, sensitivity: 'base' })
function cursorRecommendations(rows) {
  const ordered = rows.toSorted((a, b) => modelOrder.compare(cursorBase(b.model), cursorBase(a.model)))
  const picks = cursorShortlist.flatMap((match, index) => {
    const row = index === 0 ? ordered.find(({ model }) => model === 'auto-smart[optimize_for=balanced]')
      ?? ordered.find(({ model }) => match.test(cursorBase(model)))
      : ordered.find(({ model }) => match.test(cursorBase(model)))
    return row ? [row.model] : []
  })
  return [...new Set(picks)]
}

const codexFamilies = ['luna', 'terra', 'sol', 'astra']
function codexRecommendations(rows) {
  const newest = new Map()
  for (const { model } of rows) {
    const match = /^gpt-(\d+(?:\.\d+)*)-(luna|terra|sol|astra)$/i.exec(model)
    if (!match) continue
    const family = match[2].toLowerCase()
    const version = match[1].split('.').map(Number)
    const current = newest.get(family)
    if (!current || compareVersions(version, current.version) > 0) newest.set(family, { model, version })
  }
  return codexFamilies.flatMap(family => {
    const entry = newest.get(family)
    return entry ? [entry.model] : []
  })
}

function compareVersions(a, b) {
  for (let i = 0; i < Math.max(a.length, b.length); i++) {
    const diff = (a[i] ?? 0) - (b[i] ?? 0)
    if (diff !== 0) return diff
  }
  return 0
}

// The picker uses names for display and retains the original IDs for selection.
export function pickerModels(rows) {
  const cursor = rows[0]?.provider === 'cursor' && rows[0]?.externalProtocol === 'acp'
  const codex = rows[0]?.provider === 'codex' && rows[0]?.externalProtocol === 'codex'
  const shortlist = cursor ? cursorRecommendations(rows) : codex ? codexRecommendations(rows) : []
  const models = sortModelsByFamily(rows.map(({ model: id, modelName, picked, credits, reasoning, fastServiceTier, executor }) => {
    const brand = modelBrand(id) ?? modelBrand(modelName)
    return {
      id, name: modelName || id, recommended: cursor || codex ? shortlist.includes(id) : picked,
      ...reasoning ? { reasoning: reasoning.defaultEffort == null ? { efforts: reasoning.efforts } : reasoning } : {},
      ...executor ? { executor } : {},
      metadata: {
        ...brand ? { brand } : {},
        ...Number.isFinite(credits) ? { credits } : {},
        ...fastServiceTier ? { fastServiceTier } : {},
      },
    }
  }))
  if (!shortlist.length) return models
  const rank = new Map(shortlist.map((id, index) => [id, index]))
  return models.toSorted((a, b) => (rank.get(a.id) ?? rank.size) - (rank.get(b.id) ?? rank.size))
}
