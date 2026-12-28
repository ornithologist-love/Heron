import { modelBrand, sortModelsByFamily } from '../clients/providers/model-family.mjs'

// Cursor ACP route IDs carry bracketed parameters and may be rewritten to local hashes.
// Match the display-name family, and keep the original route IDs for selection.
const cursorPreferred = ['gpt-6.3-astra', 'gpt-6.2-sol', 'grok-4.7', 'gemini-helium']
const cursorBase = id => String(id ?? '').split('[', 1)[0]
const hashedRoute = id => /^local-[0-9A-F]{32}$/i.test(String(id ?? ''))
const modelOrder = new Intl.Collator('en', { numeric: true, sensitivity: 'base' })
function cursorFamily(row) {
  const named = cursorBase(row.modelName)
  if (named) return named
  return hashedRoute(row.model) ? '' : cursorBase(row.model)
}
function cursorRecommended(family) {
  return cursorPreferred.some(name => name.toLowerCase() === family.toLowerCase())
    || /^gemini-4-/i.test(family)
}
function cursorRecommendations(rows) {
  const rank = family => {
    const index = cursorPreferred.findIndex(name => name.toLowerCase() === family.toLowerCase())
    return index >= 0 ? index : cursorPreferred.length
  }
  return rows.filter(row => cursorRecommended(cursorFamily(row)))
    .toSorted((a, b) => rank(cursorFamily(a)) - rank(cursorFamily(b))
      || modelOrder.compare(cursorFamily(a), cursorFamily(b)))
    .map(row => row.model)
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
  const mapped = rows.map(({ model: id, modelName, picked, credits, reasoning, fastServiceTier, executor, description, externalRoute, accessBadge }) => {
    const brand = modelBrand(id) ?? modelBrand(modelName)
    return {
      // A product adapter's preferred route is for new sessions, not a picker shortlist.
      id, name: modelName || id, recommended: cursor || codex ? shortlist.includes(id) : !externalRoute && picked,
      ...description ? { description } : {},
      ...reasoning ? { reasoning: reasoning.defaultEffort == null ? { efforts: reasoning.efforts } : reasoning } : {},
      ...executor ? { executor } : {},
      metadata: {
        ...brand ? { brand } : {},
        ...Number.isFinite(credits) ? { credits } : {},
        ...accessBadge ? { accessBadge } : {},
        ...fastServiceTier ? { fastServiceTier } : {},
      },
    }
  })
  if (rows.some(row => Number.isInteger(row.pickerOrder))) {
    const order = new Map(rows.map(row => [row.model, Number.isInteger(row.pickerOrder) ? row.pickerOrder : Number.MAX_SAFE_INTEGER]))
    return mapped.toSorted((a, b) => order.get(a.id) - order.get(b.id))
  }
  const models = sortModelsByFamily(mapped)
  if (!shortlist.length) return models
  const rank = new Map(shortlist.map((id, index) => [id, index]))
  return models.toSorted((a, b) => (rank.get(a.id) ?? rank.size) - (rank.get(b.id) ?? rank.size))
}
