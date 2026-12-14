// Preserve the HeronAI catalog effort labels; no inference from model names.
export const EFFORT_LABELS = ['off', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max']

export function effortLadder(value) {
  if (!Array.isArray(value)) return []
  const levels = [...new Set(value.filter(label => EFFORT_LABELS.includes(label)))]
  return levels.some(level => level !== 'off') ? levels : []
}

