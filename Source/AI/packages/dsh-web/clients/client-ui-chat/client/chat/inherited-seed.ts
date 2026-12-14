/** Per-occurrence transcript filtering over already assembled Chat nodes. */

import type { ConversationGroupedView, RenderEntry } from '@deepseek-ai/dsh-client-ui-conversation/client'
import type { ChatConversationViewNode } from '../contract/chat-nodes.ts'

/**
 * Test whether a row belongs to the visible suffix, excluding closers for an inherited turn.
 * @param node - materialized Chat row.
 * @param inheritedEnd - inclusive inherited seed marker.
 * @returns whether this occurrence may show the row.
 */
export function afterInheritedSeed(node: ChatConversationViewNode | undefined, inheritedEnd: number): boolean {
  if (node === undefined || node.anchorSeq <= inheritedEnd) return false
  const { location } = node
  const turnStart = location.kind === 'turn' || location.kind === 'step' ? location.turn.start : undefined
  return turnStart === undefined || turnStart.seq > inheritedEnd
}

/**
 * Keep visible nodes and intact groups, showing only individual visible members of a group that crosses the cut.
 * @param grouped - grouped Chat entries and their member reader.
 * @param visibleKeys - visible nodes in the current transcript.
 * @returns the ordered render entries for this occurrence.
 */
export function transcriptEntriesAfter(
  grouped: ConversationGroupedView<unknown>,
  visibleKeys: ReadonlySet<string>,
): readonly RenderEntry[] {
  const entries: RenderEntry[] = []
  for (const entry of grouped.entries) {
    if (entry.kind === 'node') {
      if (visibleKeys.has(entry.key)) entries.push(entry)
      continue
    }
    const members = grouped.groupSource(entry.key).getSnapshot()?.members
    if (members === undefined || members.length === 0) continue
    const visible = members.filter(member => visibleKeys.has(member.key))
    if (visible.length === members.length) entries.push(entry)
    else entries.push(...visible)
  }
  return entries
}
