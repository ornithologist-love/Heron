export interface GitGraphEntry {
  hash: string
  hashFull: string
  parents: string[]
  subject: string
  author: string
  date: string
  refs: string[]
  message: string
}
export interface GitGraphBranch { ref: string; name: string; hashFull: string }
export interface GitGraphOptions { branch?: string; count?: number; cursor?: string }
export interface GitGraphResult {
  isRepo: boolean
  root?: string
  entries: GitGraphEntry[]
  branches: GitGraphBranch[]
  hasMore: boolean
  nextCursor?: string
  snapshot: string
}
