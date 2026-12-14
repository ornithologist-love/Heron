export type WorkflowAgentOutcome = 'completed' | 'failed' | 'cancelled'

/** Settled reason of one run (`error` maps to the `failed` display status). */
export type WorkflowStopReason = 'completed' | 'cancelled' | 'error'

/** One member agent of a workflow run (`agent-start` + optional `agent-end`). */
export interface WorkflowRunMemberView {
  /** Worker-side `agent()` call sequence number (pairs start/end). */
  seq: number
  /** Model-supplied member label. */
  label: string
  /** Phase grouping title supplied at start (absent = unphased). */
  phase?: string
  /** The member's child session id — the jump target of the row. */
  childId: string
  /** Set once `agent-end` lands; absent while the member runs. */
  outcome?: WorkflowAgentOutcome
}

/** Members of one phase, in first-seen order (title undefined = unphased). */
export interface WorkflowRunPhaseView {
  title?: string
  members: WorkflowRunMemberView[]
}

/** Display status of one run (the official panel's vocabulary). */
export type WorkflowRunStatus = 'running' | 'completed' | 'cancelled' | 'failed'

/** One folded workflow run as the Tasks page renders it. */
export interface WorkflowRunView {
  runId: string
  name: string
  /** The session the run was started from (the events' home session). */
  originSessionId: string
  status: WorkflowRunStatus
  /** Settled reason once `run-end` landed (`error` ⇔ status `failed`). */
  stopReason?: WorkflowStopReason
  /** Phase-grouped members, phases in first-seen order. */
  phases: WorkflowRunPhaseView[]
  /** Seq of the run-start event (stable ordering across runs). */
  startedSeq: number
  /** Epoch ms of the run-start event (durations and sorting). */
  startedAt: number
  /** Epoch ms of the run-end event; absent while running. */
  finishedAt?: number
}
