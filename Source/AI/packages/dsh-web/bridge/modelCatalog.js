import { modelBrand, sortModelsByFamily } from '../clients/providers/model-family.mjs'

// The picker uses names for display and retains the original IDs for selection.
export function pickerModels(rows) {
  return sortModelsByFamily(rows.map(({ model: id, modelName, picked, credits, reasoning, fastServiceTier }) => {
    const brand = modelBrand(id) ?? modelBrand(modelName)
    return {
      id, name: modelName || id, recommended: picked,
      ...reasoning ? { reasoning: reasoning.defaultEffort == null ? { efforts: reasoning.efforts } : reasoning } : {},
      metadata: {
        ...brand ? { brand } : {},
        ...Number.isFinite(credits) ? { credits } : {},
        ...fastServiceTier ? { fastServiceTier } : {},
      },
    }
  }))
}
