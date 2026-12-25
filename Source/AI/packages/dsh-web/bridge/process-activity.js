const handle = /^session_id=(\d+)[ \t]+(running|exit_code=-?\d+[^\r\n]*)(?: more_output=True)?\r?\n/
const exited = /^exit_code=(-?\d+)([^\r\n]*)(?:\r?\n|$)/
const maxOutput = 16384

// Group only confirmed handles in this turn. A different turn has its own transcript anchor.
export class ProcessActivity {
  jobs = new Map()

  start(item, callId, position, started) {
    if (!['exec_command', 'write_stdin', 'run_shell'].includes(item.text)) return undefined
    let args
    try { args = JSON.parse(item.toolInput) } catch { return undefined }
    if (!args || typeof args !== 'object') return undefined
    const command = item.text === 'run_shell' ? args.command : item.text === 'exec_command' ? args.cmd : undefined
    if (typeof command === 'string')
      return { callId, position, started, command, cwd: args.workdir, output: '', status: 'running', interruptible: Boolean(item.interruptible) }
    if (item.text === 'write_stdin' && typeof args.chars === 'string' && args.session_id > 0)
      return this.jobs.get(String(args.session_id)) ?? { callId, position, started, sessionId: String(args.session_id),
        command: '', output: '', status: 'running' }
  }

  settle(job, item, isOrigin = true) {
    job.interruptible = false
    let output = item.toolOutput ?? item.detail ?? ''
    const settled = item.status === 'completed'
    const yielded = settled && handle.exec(output)
    const exit = settled && exited.exec(output)
    const keepLiveSession = !isOrigin && !yielded && !exit && job.sessionId && this.jobs.get(job.sessionId) === job
    if (yielded) {
      job.sessionId = yielded[1]
      this.jobs.set(job.sessionId, job)
      output = output.slice(yielded[0].length)
      job.status = 'running' // A yielded handle still has output to collect, even if its process has exited.
    } else if (exit) {
      const flags = exit[2]
      job.exitCode = Number(exit[1])
      job.status = /\bcancelled=True\b/i.test(flags) ? 'interrupted' : job.exitCode === 0 && !/\btimed_out=True\b/i.test(flags) ? 'completed' : 'failed'
      output = /(?:^|\s)(?:timed_out=True|error=)/i.test(flags) ? output.slice(0, exit[0].trimEnd().length) + '\n' + output.slice(exit[0].length)
        : output.slice(exit[0].length)
    } else {
      if (item.status === 'denied' && !output) output = '已拒绝'
      if (!keepLiveSession)
        job.status = item.status === 'interrupted' || ['running', 'waiting', 'approved'].includes(item.status) ? 'interrupted' : 'failed'
    }
    if (!yielded && !keepLiveSession && job.sessionId) this.jobs.delete(job.sessionId)
    const combined = job.output + output
    if (combined.length > maxOutput) job.truncated = true
    job.output = combined.slice(-maxOutput)
    if (job.output.length && /^[\uDC00-\uDFFF]/u.test(job.output)) job.output = job.output.slice(1)
  }

  snapshot(job) {
    return {
      id: job.callId, kind: 'command', title: job.command, status: job.status, started: job.started,
      detail: (job.truncated ? '…\n' : '') + job.output,
      ...(job.interruptible ? { interruptible: true } : {}),
      terminal: { ...(job.sessionId ? { sessionId: job.sessionId } : {}), ...(typeof job.cwd === 'string' ? { cwd: job.cwd } : {}),
        ...(job.status === 'waiting' ? { yielded: true } : {}),
        ...(job.exitCode === undefined ? {} : { exitCode: job.exitCode }) },
    }
  }
}
