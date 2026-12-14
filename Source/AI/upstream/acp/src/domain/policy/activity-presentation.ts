import { z } from 'zod'
import { activityDiffsOf, type ActivityDiff } from '../../contract/activity-diffs.ts'

/** Complete presentation data, kept separately from bounded diagnostic JSON. */
export const activityPresentationSchema = z.object({
  diffs: z.array(z.object({ path: z.string(), oldText: z.string().nullable(), newText: z.string() })).optional(),
  plan: z.array(z.object({ content: z.string(), status: z.enum(['pending', 'in_progress', 'completed']) })).optional(),
  unavailable: z.enum(['too-large', 'invalid']).optional(),
})
export type AcpActivityPresentation = z.infer<typeof activityPresentationSchema>

/** Bound one presentation atomically; truncated file sides must never become a diff. */
const ACTIVITY_PRESENTATION_BYTES = 2 * 1024 * 1024
/** Trim unchanged leading/trailing lines on large full-file edits while keeping local diff context. */
const COMPACT_DIFF_THRESHOLD_CHARS = 4 * 1024
const COMPACT_DIFF_CONTEXT_LINES = 3

export function compactActivityDiff(diff: ActivityDiff): ActivityDiff {
  if (diff.oldText === null) return diff
  if (diff.oldText.length + diff.newText.length <= COMPACT_DIFF_THRESHOLD_CHARS) return diff
  const oldLines = diff.oldText.split('\n')
  const newLines = diff.newText.split('\n')
  const sharedMax = Math.min(oldLines.length, newLines.length)
  let prefix = 0
  while (prefix < sharedMax && oldLines[prefix] === newLines[prefix]) prefix += 1
  let suffix = 0
  while (
    suffix < sharedMax - prefix &&
    oldLines[oldLines.length - 1 - suffix] === newLines[newLines.length - 1 - suffix]
  ) {
    suffix += 1
  }
  const start = Math.max(0, prefix - COMPACT_DIFF_CONTEXT_LINES)
  const oldEnd = Math.min(oldLines.length, oldLines.length - suffix + COMPACT_DIFF_CONTEXT_LINES)
  const newEnd = Math.min(newLines.length, newLines.length - suffix + COMPACT_DIFF_CONTEXT_LINES)
  if (start === 0 && oldEnd === oldLines.length && newEnd === newLines.length) return diff
  return {
    path: diff.path,
    oldText: oldLines.slice(start, oldEnd).join('\n'),
    newText: newLines.slice(start, newEnd).join('\n'),
  }
}

export function boundedActivityPresentation(value: AcpActivityPresentation): AcpActivityPresentation {
  return new TextEncoder().encode(JSON.stringify(value)).byteLength > ACTIVITY_PRESENTATION_BYTES
    ? { unavailable: 'too-large' }
    : value
}

/** Normalize only known ACP display fields. Transport details remain in the audit record. */
export function activityPresentation(
  value: unknown,
  kind: 'plan' | 'tool' | 'diff',
): AcpActivityPresentation | undefined {
  if (kind === 'plan') {
    const parsed = activityPresentationSchema.shape.plan.safeParse(value)
    return parsed.success && parsed.data !== undefined ? boundedActivityPresentation({ plan: parsed.data }) : undefined
  }
  const diffs = activityDiffsOf(value).map(compactActivityDiff)
  return diffs.length === 0 ? undefined : boundedActivityPresentation({ diffs })
}
