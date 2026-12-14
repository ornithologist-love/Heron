/** The host's `ProcessActivity` union, verbatim. */
export type ProcessActivity =
  | 'read' | 'readImage' | 'search' | 'write' | 'edit' | 'commands' | 'code'
  | 'webSearch' | 'webFetch' | 'subagents' | 'plan' | 'questions' | 'tools'

/**
 * The host's `ProcessActivitySummary` shape: the ranked work of one range plus
 * the live task detail. `preparing` exists only while the selected live
 * activity has not reached its `tool/call` event.
 */
export interface ProcessActivitySummary {
  counts: { kind: ProcessActivity; count: number }[]
  running?: ProcessActivity
  runningDetail: string
  preparing?: true
}
