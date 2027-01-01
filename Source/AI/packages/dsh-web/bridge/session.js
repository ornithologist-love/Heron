import { RemoteError } from '@deepseek-ai/dsh-typert-protocol'
import { attachment } from './api.js'
import { childTranscript } from './child-transcript.js'
import { fleetSkill, skillRequest } from './skill-picker.js'
import { ProcessActivity } from './process-activity.js'
import { isSurfaceEligibleType } from '../wire/session/surface.ts'
import { planItems } from '../clients/client-ui-tool/client/tool/toolviews/plan-summary.ts'
import { feedbackCommand, installFeedback } from './feedback.js'

const imageLimits = {
  maxImageBytes: 8 * 1024 * 1024, maxImagesPerMessage: 8, maxMessageImageBytes: 9 * 1024 * 1024,
  maxImagePixels: 64 * 1024 * 1024, maxImageDimension: 16384,
  mediaTypes: ['image/png', 'image/jpeg', 'image/webp', 'image/gif'],
}

const rpc = fn => async (...args) => {
  try { return { ok: true, value: await fn(...args) } }
  catch (error) {
    return { ok: false, error: error instanceof RemoteError ? error :
      new RemoteError('gateway/internal', error.message, {}) }
  }
}

// DSH stages receipts before submitting a prompt. The MAF endpoint takes all
// bytes in the turn itself, so no file goes to the server until submission.
function installUploads(ctx) {
  const receipts = new Map()
  async function stage(sessionId, data, mediaType, name, signal, progress) {
    signal?.throwIfAborted()
    const blob = data instanceof Blob ? data : await new Response(data).blob()
    const image = mediaType !== 'text/plain'
    if (image && !imageLimits.mediaTypes.includes(mediaType)) throw Error('图片格式不受支持。')
    if (blob.size > (image ? imageLimits.maxImageBytes : 512 * 1024))
      throw Error('请上传不超过 8 MB 的图片或不超过 512 KB 的 UTF-8 文本。')
    const file = new File([blob], name || (image ? 'image' : 'attachment.txt'), { type: mediaType })
    const hash = await crypto.subtle.digest('SHA-256', await file.arrayBuffer())
    const attachmentId = Array.from(new Uint8Array(hash), n => n.toString(16).padStart(2, '0')).join('')
    const ref = { attachmentId, name: file.name, bytes: file.size }
    if (image) {
      const bitmap = await createImageBitmap(file)
      Object.assign(ref, { width: bitmap.width, height: bitmap.height, mediaType })
      bitmap.close()
    }
    signal?.throwIfAborted()
    const receiptId = crypto.randomUUID()
    if (receipts.size >= 64) receipts.delete(receipts.keys().next().value)
    receipts.set(receiptId, { sessionId, file, ref })
    progress?.({ loaded: file.size, total: file.size })
    return { receiptId, [image ? 'image' : 'file']: ref }
  }
  ctx.provide('fileUpload', {
    upload: rpc((sessionId, data, ...args) => stage(sessionId, data, 'text/plain', ...args)),
    uploadImage: rpc(stage),
  })
  return receipts
}

function stream(signal, subscribe) {
  let cleanup
  return new ReadableStream({
    start(controller) {
      if (signal.aborted) return controller.close()
      const stop = subscribe(value => controller.enqueue(value))
      cleanup = () => {
        signal.removeEventListener('abort', close)
        stop()
      }
      function close() { cleanup(); controller.close() }
      signal.addEventListener('abort', close, { once: true })
    },
    cancel() { cleanup?.() },
  })
}

function endReason(round) {
  if (round.status === 'cancelled') return { kind: 'aborted', reason: { kind: 'user' } }
  if (round.status === 'failed') {
    const failure = round.items.find(item => item.role === 'error')
    return { kind: 'error', error: {
      code: failure?.errorCode ?? 'UNKNOWN', message: failure?.text || '回合执行失败。',
    } }
  }
  return { kind: round.status }
}

// A question belongs to the parent stream, even if its originating turn has already finished.
// Only the current snapshot can open a card. Replaying transcript items cannot revive one.
function questionPresenter(host, sessionId) {
  let current, retry
  return pending => {
    if (current && current.id === pending?.id && current.turn === pending.turn) return
    current?.controller.abort()
    clearTimeout(retry)
    current = undefined
    if (!pending?.questions?.length) return
    const { id, turn, questions } = pending
    const controller = new AbortController()
    const { signal } = controller
    current = { id, turn, controller }

    async function present() {
      if (signal.aborted) return
      try {
        // The unnamed DSH waterfall closes on submit or explicit cancellation.
        // A delegated request or an unloaded listener has made no decision.
        const reply = await Promise.resolve(host.emitScoped(sessionId, 'user-questions/request',
          { questions, signal }, () => undefined)).catch(error => {
          if (error?.code === 'ASK_CANCELLED') return { answers: null }
          throw error
        })
        if (signal.aborted) return
        if (reply !== undefined) {
          await host.api('chats/' + sessionId + '/turns/' + turn + '/answer', { challenge: id, answers: reply.answers })
          return
        }
      } catch (error) {
        if (signal.aborted) return
        host.emit('api-session/error', sessionId, error.message)
      }
      // The session can start following before the composer plugin is mounted.
      // A failed POST also needs a fresh card, never an automatic resubmission.
      retry = setTimeout(present, 500)
    }
    void present()
  }
}

const orchestrationTools = new Set(['Spawn', 'ContinueAgent', 'Fanout', 'GroupChat', 'Wait', 'Handoff'])

function externalActivity(tool, callId, kind, status, started) {
  const terminal = tool.terminal
  const detail = terminal?.output ?? tool.detail
  const delegated = tool.agent || orchestrationTools.has(tool.text)
  const agent = tool.agent
  return { id: callId, kind, status, started, title: terminal?.command ?? tool.text,
    ...(terminal ? { terminal: { cwd: terminal.cwd, exitCode: terminal.exitCode } } : {}),
    ...(detail ? { detail } : {}), ...(tool.patch ? { patch: tool.patch } : {}),
    ...(delegated ? { delegation: { name: tool.text, task: agent?.assignment, seat: agent?.seat,
      round: agent?.round, rounds: agent?.rounds, error: status === 'failed' ? tool.toolOutput : undefined } } : {}),
    ...(tool.interruptible === true ? { interruptible: true } : {}),
  }
}

// MAF snapshots replace the mutable tail, whereas DSH requires contiguous
// durable events and a separate, densely numbered assistant preview stream.
class Journal {
  cursor = -1
  revision = 0
  completed = 0
  boundaries = new Map()
  turn = 0
  pending = new Map()

  event(type, data, time = this.time) {
    const event = { type, data, seq: ++this.cursor, time }
    if (isSurfaceEligibleType(type)) event.surfaceOp = 'append'
    if (type === 'tool/call' || type === 'tool/result') this.onTool?.(event)
    this.send({ type: 'event', event })
  }

  frame(data) {
    this.send({ type: 'assistant-stream', frame: {
      ...data, attemptId: this.live.id, revision: ++this.revision,
    } })
  }

  preview(id, text, kind = 'text', removedIndent = 0) {
    // A late phase can change the prefix. Restart instead of slicing the
    // normalized text at an offset measured against the original text.
    if (!this.live || this.live.id !== id || this.live.kind !== kind || this.live.removedIndent !== removedIndent) {
      if (this.live) {
        this.frame({ type: 'end', index: this.live.index, outcome: { kind: 'superseded' } })
      }
      this.live = { id, kind, index: 0, length: 0, removedIndent }
      this.frame({ type: 'start', ...this.position, startedAfterSeq: this.cursor })
    }
    const delta = text.slice(this.live.length)
    if (!delta) return
    this.live.length = text.length
    this.frame({ type: 'chunk', index: this.live.index++, time: Date.now(),
      chunk: { type: kind === 'reasoning' ? 'reasoning-delta' : 'text-delta', index: 0, text: delta } })
  }

  activityKind(title) {
    if (/^(命令|Codex · 命令|ACP · execute)/i.test(title)) return 'command'
    if (/^(文件|修改|编辑|Codex · 文件修改|ACP · (edit|delete|move))/i.test(title)) return 'file'
    if (/^(MCP|Codex · MCP)/i.test(title)) return 'mcp'
    return 'tool'
  }

  results(round, running) {
    for (const [i, call] of this.pending) {
      const tool = round.items[i]
      if (call.external) {
        const nextStatus = !running && ['running', 'waiting', 'approved'].includes(tool.status) ? 'interrupted'
          : tool.status ?? (running ? 'running' : 'completed')
        const activity = externalActivity(tool, call.callId, this.activityKind(tool.text), nextStatus, call.started)
        const key = JSON.stringify(activity)
        if (key !== call.key) {
          call.key = key
          this.event('agent/activity', { turn: call.turn, step: call.step, provider: call.provider, activity }, tool.ended ?? call.started)
        }
        // ACP can send sources or edit details after its completion notification.
        if (!running || (!/^ACP · /u.test(tool.text) &&
            !['waiting', 'approved', 'running'].includes(nextStatus))) this.pending.delete(i)
        continue
      }
      if (running && ['waiting', 'approved', 'running'].includes(tool.status)) {
        if (call.process && call.process.callId === call.callId && call.process.interruptible !== Boolean(tool.interruptible)) {
          call.process.interruptible = Boolean(tool.interruptible)
          this.processEvent(call.process)
        }
        continue
      }
      if (call.process) {
        this.processes.settle(call.process, tool, call.process.callId === call.callId)
        this.processEvent(call.process, tool.ended)
        this.pending.delete(i)
        continue
      }
      const update = tool.text === 'update_plan'
      const accepted = update && tool.status === 'completed' && tool.toolOutput === 'Plan updated'
      if (accepted && !tool.parent && call.todos) {
        this.todos = call.todos
        this.event('todo/write', { todos: this.todos }, tool.ended ?? call.started)
      }
      const images = tool.status === 'completed' ? this.images.get(tool.image) ?? [] : []
      const meta = tool.patch ? { appliedPatch: tool.patch } : images.length ? { path: tool.detail } : tool.presentation
      const questionError = tool.text === 'ask_user_question' && tool.status === 'interrupted'
        && (tool.toolOutput === 'ASK_CANCELLED' || tool.toolOutput === 'ASK_ABORTED')
      this.event('tool/result', { turn: call.turn, step: call.step,
        ...(questionError ? { error: { name: 'UserQuestionError', code: tool.toolOutput } } : {}),
        ...(tool.status === 'completed' && meta ? { meta } : {}), message: {
        id: this.id + '/' + i, role: 'tool', source: { kind: 'tool', callId: call.callId },
        toolCallId: call.callId, isError: update ? !accepted : ['failed', 'interrupted', 'denied'].includes(tool.status),
        content: [...images.map(attachment => ({ type: 'image', attachment })), { type: 'text', text: tool.toolOutput ?? (tool.detail || ({
          denied: '已拒绝', interrupted: '已中断', failed: '工具执行失败',
        }[tool.status] ?? '未记录工具输出')) }],
      } }, tool.ended ?? call.started)
      this.pending.delete(i)
    }
  }

  processEvent(job, time) {
    this.event('agent/activity', { ...job.position, provider: 'local-process', activity: this.processes.snapshot(job) }, time ?? job.started)
  }

  checkpoints = new Set()
  nativeCompactions = new Map()

  nativeCompaction(round, index) {
    const item = round.items[index]
    const compactionId = 'native/' + round.id + '/' + item.id
    const turn = this.turn
    const previous = this.nativeCompactions.get(index)
    if (!previous) {
      this.event('compaction/start', { compactionId, turn, native: true, timed: item.started != null }, item.started ?? item.ended)
    }
    const status = item.status === 'running' && round.status !== 'running' ? 'interrupted' : item.status
    this.nativeCompactions.set(index, { status, text: item.text, detail: item.detail })
    if (status === 'running') return
    const ended = item.ended ?? round.ended
    if ((previous?.status === 'running' ? '' : previous?.text ?? '') !== item.text) {
      const summary = item.text ? [{ type: 'text', text: item.text }] : []
      this.event('compaction/summary', { compactionId, turn, summary }, ended)
    }
    if (previous?.status === status && previous.detail === item.detail) return
    const error = status === 'failed' ? item.detail || undefined
      : status === 'interrupted' ? 'trajectory.compaction-interrupted' : undefined
    this.event('compaction/end', { compactionId, turn, status, error }, ended)
  }
  manualCompaction = null

  startManualCompaction({ commandId, started }) {
    this.manualCompaction = commandId
    this.event('command/run', { commandId, name: 'compact' }, started)
    this.event('compaction/start', { compactionId: commandId, sourceCommandId: commandId, turn: null }, started)
  }

  endManualCompaction(commandId, status, time) {
    this.event('compaction/end', { compactionId: commandId, sourceCommandId: commandId, status }, time)
    this.event('command/done', { commandId, kind: status === 'completed' ? 'success' : 'error' }, time)
    this.manualCompaction = null
  }

  checkpoint(item) {
    if (this.checkpoints.has(item.id)) return
    this.checkpoints.add(item.id)
    const commandId = item.sourceCommandId
    const summary = [{ type: 'text', text: item.text }]
    if (commandId) {
      if (this.manualCompaction !== commandId) this.startManualCompaction({ commandId, started: item.started })
      this.event('compaction/summary', { compactionId: commandId, sourceCommandId: commandId, committed: true, summary }, item.ended)
      this.endManualCompaction(commandId, 'completed', item.ended)
    } else {
      const compactionId = item.id
      this.event('compaction/start', { compactionId, turn: item.status === 'manual' ? null : this.turn })
      this.event('compaction/summary', { compactionId, committed: true, summary })
      this.event('compaction/end', { compactionId, status: 'completed' })
    }
  }

  append(round, source) {
    if (this.id !== round.id) {
      this.id = round.id
      this.time = round.started
      this.step = this.index = 0
      this.processes = new ProcessActivity()
      this.event('turn/start', { turn: ++this.turn })
    }
    const running = round.status === 'running'
    for (const index of this.nativeCompactions.keys()) this.nativeCompaction(round, index)
    for (; this.index < round.items.length; this.index++) {
      const item = round.items[this.index]
      if (item.role === 'error') continue
      if (item.role !== 'tool' || item.text === 'update_plan') this.results(round, running)
      if (item.role === 'native-compaction') {
        this.nativeCompaction(round, this.index)
        continue
      }
      if (item.role === 'compaction') {
        if (item.status !== 'manual') this.checkpoint(item)
        continue
      }
      if (!this.position) {
        this.position = { turn: this.turn, step: ++this.step }
        this.event('step/start', this.position)
      }
      const id = this.id + '/' + this.index
      const content = [{ type: 'text', text: item.text }]
      if (item.role === 'user') {
        const images = this.images.get(item.id)
        if (images?.length) {
          const lines = item.text.split('\n')
          for (const image of images) {
            const i = lines.findLastIndex(line => line === '📎 ' + image.name || line === '[附件：' + image.name + ']')
            if (i >= 0) lines.splice(i, 1)
          }
          content[0].text = lines.join('\n').trim()
          if (!content[0].text) content.pop()
          content.unshift(...images.map(attachment => ({ type: 'image', attachment })))
        }
        const rpcId = this.index === 0 && !round.seed ? round.id : item.id
        const message = { role: 'user', id, content, source: rpcId ? { kind: 'user', rpcId } : { kind: 'user' } }
        if (this.index === 0 && !round.seed) {
          message.source.fleetKey = this.chatID + '/' + round.id
          if (round.origin) message.source.fleetOrigin = round.origin
        }
        if (item.refs?.length) message.source.fleetRefs = item.refs
        if (item.parent) {
          // DSH identifies a steer by the next-step inbox claim preceding its message.
          this.event('agent/inbox/spliced', { target: 'next-step', start: 0, inserted: [message] })
          this.event('agent/inbox/spliced', { target: 'next-step', start: 0, removedCount: 1, inserted: [] })
        }
        this.event('user/message', message)
      } else if (item.role === 'reasoning') {
        if (running && this.index === round.items.length - 1) {
          this.preview(id, item.text, 'reasoning')
          break
        }
        this.event('assistant/message', { ...this.position, stream: [],
          message: { role: 'assistant', id, content: [{ type: 'reasoning', text: item.text }], source: { kind: 'model', ...source } },
          ...(round.status === 'cancelled' ? { interrupted: true } : {}) })
        if (this.live) {
          this.frame({ type: 'end', index: this.live.index,
            outcome: { kind: 'committed', eventType: 'assistant/message', seq: this.cursor } })
          this.live = null
        }
        this.event('step/end', this.position)
        this.position = null
      } else if (item.role === 'assistant') {
        // Some streams omit phase. A following tool identifies the preceding
        // progress message without treating an unlabelled final answer as prose.
        const commentary = item.phase === 'commentary'
          || (!item.phase && round.items[this.index + 1]?.role === 'tool')
        const text = commentary
          ? item.text.replace(/^((?:[ \t]*(?:\r\n|\r(?!\n)|\n))*)(?: {4}| {0,3}\t)[ \t]*(?=[^ \t\r\n])/u, '$1')
          : item.text
        content[0].text = text
        if (running && (item.status === 'streaming' || (!item.status && this.index === round.items.length - 1))) {
          // Wait for the first non-blank character before committing its prefix to an append-only stream.
          if (/[^ \t\r\n]/u.test(text)) this.preview(id, text, 'text', item.text.length - text.length)
          break
        }
        this.event('assistant/message', { ...this.position, stream: [],
          message: { role: 'assistant', id, content, ...(item.phase ? { phase: item.phase } : {}),
            source: { kind: 'model', ...source } },
          ...(round.status === 'cancelled' || item.status === 'interrupted' ? { interrupted: true } : {}) })
        if (this.live) {
          this.frame({ type: 'end', index: this.live.index,
            outcome: { kind: 'committed', eventType: 'assistant/message', seq: this.cursor } })
          this.live = null
        }
        this.event('step/end', this.position)
        this.position = null
      } else if (item.role === 'tool') {
        if (/^(?:codex|acp)__/.test(item.text)) continue // historical synthetic approval rows
        // Child tools keep their full owner-prefixed ID for updates and interruption.
        const external = item.agent || orchestrationTools.has(item.text) || typeof item.id === 'string' && /(?:^|:)(?:codex\/|acp-|ag-ui-)/.test(item.id)
        const callId = (round.originId ?? this.id) + '/' + item.id
        // Older snapshots lack per-call clocks. Start live timers on first sight;
        // a settled call without a start time has no measurable duration.
        const started = item.started ?? item.ended ?? (running ? Date.now() : round.ended ?? round.started)
        if (!external && ['exec_command', 'write_stdin', 'run_shell'].includes(item.text)) {
          // Finish earlier launch receipts first; a following poll can then find the original card.
          this.results(round, running)
          const process = this.processes.start(item, callId, this.position, started)
          if (process) {
            this.pending.set(this.index, { process, callId })
            if (process.callId === callId) this.processEvent(process)
            continue
          }
        }
        if (external) {
          const status = item.status ?? (running ? 'running' : 'completed')
          const provider = source?.provider ?? 'external'
          const activity = externalActivity(item, callId, this.activityKind(item.text), status, started)
          this.pending.set(this.index, { ...this.position, callId, started, external: true, provider, key: JSON.stringify(activity) })
          this.event('agent/activity', { ...this.position, provider, activity }, item.ended ?? started)
        } else {
          let todos
          if (item.text === 'update_plan' && item.toolInput) {
            try { todos = planItems(JSON.parse(item.toolInput)) } catch { /* Truncated preview: keep the raw call. */ }
          }
          this.pending.set(this.index, { ...this.position, callId, started, todos })
          this.event('tool/call', { ...this.position, callId, name: item.text,
            arguments: item.toolInput ?? (item.parent ? JSON.stringify({ parent: item.parent,
              ...(item.text.startsWith('file_access_') && item.detail ? { fileName: item.detail } : {}) }) : '未记录工具参数') }, started)
        }
      }
    }
    this.results(round, running)
    if (running) return
    this.nativeCompactions.clear()
    for (const job of this.processes.jobs.values()) {
      // Historical turns must not keep a live spinner or claim an unobserved exit.
      job.status = round.status === 'cancelled' ? 'interrupted' : 'waiting'
      this.processEvent(job, round.ended)
    }
    if (this.position) this.event('step/end', this.position)
    this.position = null
    this.time = round.ended ?? this.time
    this.event('turn/end', { turn: this.turn, reason: endReason(round) })
    if (!round.seed) this.completed++
    this.boundaries.set(this.cursor, this.completed)
  }

  images = new Map()
  accept(data, projections, send) {
    this.chatID = data.chat.id
    for (const [id, images] of Object.entries(data.images ?? {})) this.images.set(id, images)
    const first = !this.open
    const records = []
    const frames = []
    this.send = first ? entry => (entry.type === 'event' ? records : frames).push(entry) : send
    // Historical models may have left the catalog. The renderer uses empty strings for unknown provenance.
    const source = projections.values.modelSelection?.next ?? { provider: '', model: '' }
    if (first && data.seed?.length === 1 && data.seed[0].role === 'compaction') {
      this.time = data.rounds[0]?.started ?? data.chat.updated
      this.checkpoint(data.seed[0])
    } else if (first && data.seed?.length) {
      this.append({ id: 'seed', started: data.rounds[0]?.started ?? data.chat.updated,
        items: data.seed, status: 'completed', seed: true }, source)
    }
    const operation = data.manualCompaction
    const pending = this.manualCompaction
    const hasCheckpoint = pending !== null && data.rounds.some(round => round.items.some(item => item.sourceCommandId === pending))
    if (pending !== null && pending !== operation?.commandId && !hasCheckpoint)
      this.endManualCompaction(pending, 'failed', Date.now())
    for (const [offset, round] of data.rounds.entries()) {
      if (data.from + offset >= this.completed) {
        const selected = round.selection
        this.append(round, selected ? { provider: selected.provider, model: selected.model } : source)
      }
      // A manual checkpoint can land after turn/end. Never replay the turn.
      for (const item of round.items) if (item.role === 'compaction' && item.status === 'manual') this.checkpoint(item)
    }
    if (operation && this.manualCompaction !== operation.commandId) this.startManualCompaction(operation)
    if (first) {
      this.open = true
      if (this.todos) projections.values.todos = this.todos
      send({ type: 'snapshot', cursor: this.cursor, records, hasMore: false, projections,
        header: { version: 2, id: data.chat.id, createdAt: data.rounds[0]?.started ?? data.chat.updated,
          cwd: data.chat.workspace, isSeeded: Boolean(data.seed?.length) },
        assistantStream: { revision: 0 } })
      for (const frame of frames) send(frame)
    }
    this.send = null
  }
}

export function installSessions(ctx, host) {
  const { info, api, emit } = host
  const receipts = installUploads(ctx)
  const controls = new Set()
  // Docking consumes the same bounded tool-event tail as the conversation.
  const activity = new Map()
  host.toolEvents = (id, after = 0, signal, wait = false) => {
    const read = () => {
      const rows = activity.get(id)?.events ?? []
      return { events: rows.filter(e => e.seq > after), lastSeq: rows.at(-1)?.seq ?? after }
    }
    const log = activity.get(id)
    if (!wait || signal?.aborted || (log?.events.at(-1)?.seq ?? 0) > after) return Promise.resolve(read())
    return new Promise(resolve => {
      const ready = () => {
        clearTimeout(timer)
        signal?.removeEventListener('abort', ready)
        log?.listeners.delete(ready)
        resolve(read())
      }
      const timer = setTimeout(ready, log ? 15000 : 1000)
      signal?.addEventListener('abort', ready, { once: true })
      log?.listeners.add(ready)
    })
  }
  const chats = new Map(info.chats.map(chat => [chat.id, chat]))
  installFeedback(host, chats, rpc)
  const imageIndex = new Map()
  function get(id) {
    const chat = chats.get(id)
    if (!chat) throw Error('会话不可用。')
    return chat
  }

  function queueSource(item) {
    const source = { kind: 'user', rpcId: item.id }
    const fleet = host.fleet
    if (!fleet || !(item.origin || item.fleetTargets || item.fleetRefs?.length || item.refs?.length)) return source
    const name = id => fleet.name(id) || fleet.t('untitled')
    const labels = []
    if (item.origin) labels.push(fleet.t('from') + ' ' + item.origin.name)
    if (item.fleetTargets) labels.push(item.fleetTargets.length
      ? fleet.t('sendTo') + ' ' + item.fleetTargets.map(name).join('、') : fleet.t('solo'))
    if (item.fleetRefs) labels.push(...item.fleetRefs.map(id => '@' + name(id)))
    if (item.refs) labels.push(...item.refs.map(ref => '@' + ref.name))
    return { ...source, queueLabel: labels.join(' · '), fixedSender: !!item.origin,
      separateTurn: !!(item.origin || item.fleetTargets) }
  }

  function inboxRows(items) {
    return (items ?? []).map(item => ({
      id: item.id, role: 'user', source: queueSource(item),
      content: [
        ...(item.text ? [{ type: 'text', text: item.text }] : []),
        ...(item.files ?? []).map(attachment => ({ type: 'file', attachment })),
      ],
    }))
  }
  // Agent status and the live input channel can change between durable saves.
  // Use a monotonic projection cursor without changing the sidebar's last-message time.
  const revisions = new Map()
  function projections(chat, includeTodos = true) {
    const model = info.models.find(m => m.id === chat.model)
    const todos = includeTodos && activity.get(chat.id)?.todos
    return { asOfSeq: revisions.get(chat.id) ?? chat.updated, values: {
      ...(todos ? { todos } : {}),
      agentPreset: host.fleet?.group(chat.id)?.leader === chat.id ? null : info.allowAgentOrchestration && model && model.externalProtocol !== 'ag-ui'
        ? (chat.orchestrate ? 'orchestrated' : 'solo') : null,
      runningAgentPreset: chat.runningSelection ? (chat.runningSelection.orchestrate ? 'orchestrated' : 'solo') : null,
      dshHistory: chat.dshHistory ? {
        busy: Boolean(chat.compactingHistory), continued: Boolean(chat.hasContinuation), archived: Boolean(chat.archived),
        modelReady: model?.executor === 'api',
      } : null,
      contextPressure: { pressureTokens: chat.contextTokens ?? undefined, contextWindow: model?.window ?? undefined },
      // Extensions.AI includes cache reads in input. DSH sums disjoint buckets.
      tokenUsage: !chat.totalTokens ? undefined : {
        totalTokens: chat.totalTokens, cacheReadReported: chat.cachedInputTokens != null,
        uncachedInputTokens: (chat.inputTokens ?? 0) - (chat.cachedInputTokens ?? 0),
        cacheReadTokens: chat.cachedInputTokens ?? 0, cacheWriteTokens: 0,
        outputTokens: chat.outputTokens ?? 0,
      },
      subagentCatalog: chat.subagentCatalog ?? [],
      workingDirectory: chat.workspace,
      title: chat.title, modelSelection: host.modelSelection(chat), permissions: host.permissionSelection(chat),
      sessionListMetadata: { blank: chat.blank, lastPromptAt: chat.blank ? null : chat.updated },
      inbox: { 'next-turn': inboxRows(chat.queued), 'next-step': inboxRows(chat.steering),
        ...(chat.canSteer != null ? { canSteer: chat.canSteer } : {}) }, imageLimits, conversationContinuation: null,
    } }
  }
  function summary(chat) {
    return {
      sessionId: chat.id, cwd: chat.workspace, updatedAt: chat.updated, running: Boolean(chat.active),
      ...(chat.parentSessionId ? { parentSessionId: chat.parentSessionId, origin: 'subagent' } : {}),
      agentAvailable: true, formatStatus: 'current', blank: chat.blank,
      projections: { kind: 'sequenced', ...projections(chat, false) },
    }
  }
  let modelIds = new Set(info.models.map(model => model.id))
  function publish(chat, modelChanged = false) {
    const old = chats.get(chat.id)
    if (old && (old.updated > chat.updated || (old.updated === chat.updated && !modelChanged &&
      old.contextTokens === chat.contextTokens && old.active === chat.active && old.canSteer === chat.canSteer &&
      old.totalTokens === chat.totalTokens && old.inputTokens === chat.inputTokens &&
      old.outputTokens === chat.outputTokens && old.cachedInputTokens === chat.cachedInputTokens &&
      old.title === chat.title && old.model === chat.model &&
      old.dshHistory === chat.dshHistory && old.compactingHistory === chat.compactingHistory &&
      old.hasContinuation === chat.hasContinuation && old.feedbackSupported === chat.feedbackSupported &&
      old.effort === chat.effort && old.fast === chat.fast && old.orchestrate === chat.orchestrate &&
      JSON.stringify(old.subagentCatalog) === JSON.stringify(chat.subagentCatalog) &&
      old.permission === chat.permission && old.readOnly === chat.readOnly && old.archived === chat.archived))) return
    revisions.set(chat.id, Math.max(chat.updated, (revisions.get(chat.id) ?? old?.updated ?? -1) + 1))
    chats.set(chat.id, chat)
    if (old && (old.model !== chat.model || modelChanged || old.feedbackSupported !== chat.feedbackSupported)) emit('commands/change', chat.id)
    const i = info.chats.findIndex(c => c.id === chat.id)
    if (i >= 0) info.chats[i] = chat
    host.fleet?.publish(chat)
    const row = summary(chat)
    emit('api-session/added', row)
    if (old?.active !== chat.active) emit('api-session/status', chat.id, row.running)
    if (old?.updated !== chat.updated) emit('api-session/activity', chat.id, chat.updated)
    for (const send of controls) send({ type: 'projection', sessionId: chat.id, seq: row.projections.asOfSeq,
      changes: Object.entries(row.projections.values).map(([key, val]) => ({ key, val })) })
  }
  host.publishChat = publish
  host.subscribe(() => {
    const ids = new Set()
    const nextIds = new Set(info.models.map(model => model.id))
    for (const chat of info.chats) {
      ids.add(chat.id)
      publish(chat, modelIds.has(chat.model) !== nextIds.has(chat.model))
    }
    modelIds = nextIds
    for (const id of chats.keys()) if (!ids.has(id)) {
      chats.delete(id)
      revisions.delete(id)
      for (const [key, entry] of imageIndex) if (entry.chatId === id) imageIndex.delete(key)
      emit('api-session/removed', id)
    }
  })

  function control(signal) {
    return stream(signal, send => {
      send({ type: 'baseline', value: {
        projections: Object.fromEntries(info.chats.map(chat => [chat.id, projections(chat)])),
      } })
      controls.add(send)
      return () => controls.delete(send)
    })
  }

  function follow({ address }, signal) {
    const child = address.kind === 'subagent' ? address.childSessionId : undefined
    const id = get(child ? address.parentSessionId : address.sessionId).id
    const key = child ?? id
    const journal = new Journal()
    const positions = new Map()
    const log = { boundaries: journal.boundaries, events: [], listeners: new Set() }
    activity.set(key, log)
    journal.onTool = event => {
      log.events.push(event)
      if (log.events.length > 512) log.events.shift()
      for (const notify of log.listeners) notify()
    }
    return stream(signal, send => {
      const receipts = !child && host.fleet ? host.fleet.follow(id) : null
      const presentQuestion = child ? null : questionPresenter(host, id)
      const stop = host.follow(id, data => {
        if (data.receiptUpdates) receipts?.observe(data.receiptUpdates)
        receipts?.observe(data.rounds)
        publish(data.chat)
        for (const [message, list] of Object.entries(data.images ?? {}))
          for (const [index, ref] of (list ?? []).entries())
            if (ref?.attachmentId) imageIndex.set(ref.attachmentId, { chatId: id, message: ref.message ?? message, index: ref.index ?? index })
        if (child) {
          const transcript = childTranscript(data, child, positions)
          if (transcript) {
            const value = projections(transcript.chat)
            value.values.agentPreset = null
            journal.accept(transcript, value, send)
          }
          return
        }
        for (const request of data.opens ?? []) emit('sidebar/open', request)
        const first = !journal.open
        journal.accept(data, projections(data.chat), send)
        // The chat timestamp can remain unchanged over several tool updates.
        if (journal.todos !== log.todos) {
          log.todos = journal.todos
          log.todoSeq = Math.max(revisions.get(id) ?? data.chat.updated, (log.todoSeq ?? -1) + 1)
          if (!first) for (const notify of controls) notify({ type: 'projection', sessionId: id, seq: log.todoSeq,
            changes: [{ key: 'todos', val: log.todos }] })
        }
        host.approval?.(data.chat, data.pending ?? null)
        presentQuestion(data.question)
      }, () => emit('api-session/error', id, '连接中断，正在重新连接…'))
      return () => {
        stop()
        presentQuestion?.(null)
        receipts?.release()
        if (activity.get(key) === log) activity.delete(key)
        for (const notify of log.listeners) notify()
        const chat = chats.get(id)
        if (!child && chat) host.approval?.(chat, null)
      }
    })
  }

  async function create({ sessionId, workspaceId, cwd, fresh = false }) {
    const workspace = workspaceId ?? (cwd ? host.workspaceId(cwd) : host.defaultWorkspace())
    if (!workspace) throw Error('请选择已授权的工作区。')
    // The target may still be discovering its only available executor.
    if (!info.models.length && info.pendingLocalModels > 0) {
      for await (const catalog of host.snapshots(AbortSignal.timeout(15000), () => info)) {
        if (catalog.models.length || !catalog.pendingLocalModels) break
      }
    }
    const preset = host.defaultPermission()
    const existing = sessionId ? get(sessionId) : !fresh && info.chats.find(c =>
      c.blank && !host.fleet?.group(c.id) && !c.archived && !c.active && preset !== 'danger-full-access' && c.permission === preset &&
      info.models.some(m => m.id === c.model) && host.workspaceId(c.workspace) === workspace)
    if (existing) {
      if (!existing.blank || existing.archived || existing.active || host.workspaceId(existing.workspace) !== workspace)
        throw Error('无法复用该草稿。')
      return { sessionId: existing.id }
    }
    const model = host.defaultModel()
    if (!model && (info.chatAccess.remote || !info.chatAccess.interactive))
      throw Error(info.pendingLocalModels > 0 ? '正在读取目标机器的模型，请稍后重试。' : '目标机器暂无可用模型。')
    if (!model) throw Error('请先在设置中添加模型。')
    const effort = host.defaultEffort?.()
    const chat = await api('chats', { workspace, model, useDefaultPermission: info.chatAccess.interactive, readOnly: preset === 'read-only', ...(effort ? { effort } : {}) })
    await host.refresh()
    return { sessionId: chat.id }
  }

  async function prompt({ requestId, sessionId, content, mode }, signal) {
    const chat = get(sessionId)
    const path = 'chats/' + chat.id + '/turns'
    const choice = host.fleet?.choice(chat.id)
    const refs = host.fleet?.refs(chat.id) ?? []
    host.fleet?.validate(chat.id, choice, refs)
    const fleetRefs = refs.length ? refs : undefined
    const permission = host.permissionSelection(chat)?.currentValue ?? chat.permission
    const text = content.filter(part => part.type === 'text').map(part => part.text).join('')
    const parts = content.filter(part => part.type !== 'text')
    const files = await Promise.all(parts.map(async part => {
      if (part.type === 'image') return { name: 'image', mediaType: part.mediaType, base64: part.data }
      const receipt = receipts.get(part.receiptId)
      if (receipt?.sessionId !== sessionId) throw Error('附件已失效，请重新选择。')
      return { ...await attachment(receipt.file), width: receipt.ref.width, height: receipt.ref.height }
    }))
    const external = host.info.models.find(m => m.id === chat.model)?.externalProtocol
    // Routing and skill discovery need their own tool scope. Ordinary steers can include references.
    const separate = !!choice || /^\/fleet-skill(?:\s|$)/.test(text)
    if (!separate && chat.active && mode === 'steer' && info.chatAccess.remote && !external)
      await api(path, { id: requestId, text, files, mode, permission, steerTurn: chat.active, fleetRefs }, 'POST', signal)
    else if (!separate && chat.active && mode === 'steer' && chat.canSteer !== false)
      await api(path + '/' + chat.active + '/steer', { target: 'main', text, requestId, files,
        permission, queueIfClosed: true, fleetRefs }, 'POST', signal)
    else
      await api(path, { id: requestId, text, files, mode: chat.active ? 'queue' : separate ? undefined : mode, permission,
        fleetTargets: choice?.targets, fleetGroup: choice?.groupID, fleetRefs }, 'POST', signal)
    if (choice && host.fleet.choice(chat.id) === choice) host.fleet.choose(chat.id, null)
    if (refs.length && host.fleet.refs(chat.id) === refs) host.fleet.clearRefs(chat.id)
    for (const part of parts) receipts.delete(part.receiptId)
    return { accepted: true }
  }

  const agentCatalogs = new Map()
  host.skillContext = sessionId => {
    const chat = chats.get(sessionId)
    if (!chat) return undefined
    return { chat, model: info.models.find(m => m.id === chat.model) }
  }
  async function agentCommands(chat) {
    const key = JSON.stringify([chat.model, chat.workspace])
    if (!agentCatalogs.has(key)) {
      const request = api('chats/' + encodeURIComponent(chat.id) + '/commands', undefined, 'GET')
        .then(items => items.filter(c => !['file', 'model', 'skills'].includes(c.name)).map(c => ({
          name: c.name, description: c.description || c.name, input: { hint: '输入任务', attachments: true },
        })))
      agentCatalogs.set(key, request)
      const clear = () => agentCatalogs.delete(key)
      request.then(rows => rows.length ? setTimeout(clear, 60000) : clear(), clear)
    }
    return agentCatalogs.get(key)
  }

  async function commands(sessionId, signal) {
    const chat = get(sessionId)
    const model = info.models.find(m => m.id === chat.model)
    const feedback = host.feedbackAvailable(sessionId) ? [feedbackCommand] : []
    const routing = fleetSkill(host, model)
    if (routing) feedback.push(routing)
    if (model?.agentCommands) return [...feedback, { name: 'skills', description: '查看当前执行器的技能与命令' },
      ...(await agentCommands(chat).catch(() => [])).filter(row => !feedback.some(item => item.name === row.name))]
    if (model?.externalProtocol) return routing ? [...feedback, { name: 'skills', description: '查看可用技能' }] : feedback
    const rows = [...feedback,
      { name: 'compact', description: '压缩当前会话上下文' },
      { name: 'permission', description: '切换权限' },
    ]
    if (info.skills || routing) rows.push({ name: 'skills', description: '查看可用技能' })
    if (!info.skills) return rows
    const skills = await api('skills', undefined, 'GET', signal).catch(() => {
      signal?.throwIfAborted()
      return [] // /skills still opens its own retryable picker if discovery fails here.
    })
    for (const skill of skills) {
      if (!skill.name || ['file', 'model'].includes(skill.name) || rows.some(row => row.name === skill.name)) continue
      rows.push({ name: skill.name, description: skill.description || skill.name,
        input: { hint: '输入技能任务', attachments: true } })
    }
    return rows
  }
  const list = rpc(commands)
  host.remote.commands = {
    list,
    execute: rpc(async (sessionId, line, attachments = []) => {
      const [name, ...args] = line.trim().slice(1).split(/\s+/)
      const commandId = crypto.randomUUID()
      const scope = ctx.get('sessions')?.scope(sessionId)
      const notify = (level, text) => scope?.get('conversation')?.input.for(scope).notify(level, text)
      const model = info.models.find(m => m.id === get(sessionId).model)
      if (name === 'feedback' && info.feedbackSupported) {
        if (attachments.length) throw Error('/feedback 不接受附件。')
        const text = line.trim().slice(name.length + 1).trim()
        const carried = await host.remote.sessionFeedback.record({ sessionId, text })
        if (!carried.ok) throw carried.error
        if (!carried.value.ok) throw Error('反馈保存失败，请检查内容长度或会话状态。')
        notify('info', '反馈已保存在本机。')
        return { commandId, result: { kind: 'success' } }
      }
      if (name === 'skills') {
        return undefined // The local command decoration owns the searchable picker.
      } else if (model?.agentCommands || (name === 'fleet-skill' && fleetSkill(host, model))) {
        await prompt({ requestId: commandId, sessionId, content: [{ type: 'text', text: line }, ...attachments] })
      } else if (name === 'compact') {
        if (args.length || attachments.length) throw Error('/compact 不接受参数或附件。')
        try {
          const path = 'chats/' + get(sessionId).id
          publish(await api(path + '/turns', { id: commandId, text: '', mode: 'compact' }))
        } catch (error) {
          notify('error', error.message)
          return { commandId, result: { kind: 'error', text: error.message } }
        }
      } else {
        const skill = (await commands(sessionId)).find(row => row.input && row.name === name)
        if (!skill) return undefined
        await prompt({ requestId: commandId, sessionId,
          content: [{ type: 'text', text: skillRequest(name) + '\n' + line.trim().slice(name.length + 1).trim() }, ...attachments] })
      }
      return { commandId, result: { kind: 'success' } }
    }),
  }
  Object.assign(host.remote.session ??= {}, {
    commandCatalog: list,
    attachment: rpc(async ({ sessionId, attachment }) => {
      const indexed = attachment?.attachmentId ? imageIndex.get(attachment.attachmentId) : undefined
      const chat = (indexed ? chats.get(indexed.chatId) : undefined)
        ?? chats.get(sessionId)
        ?? [...chats.values()].find(parent => parent.subagentCatalog?.some(child => child.id === sessionId))
        ?? get(sessionId)
      const message = attachment?.message ?? indexed?.message
      const index = attachment?.index ?? indexed?.index
      if (message === undefined || index === undefined) throw Error('图片附件索引不可用。')
      const path = 'chats/' + chat.id + '/images/' + encodeURIComponent(message) + '/' + index
      const image = await api(path, undefined, 'GET')
      return { attachment: { ...attachment, mediaType: image.mediaType }, data: image.data }
    }),
    control, follow, create: rpc(create), prompt: rpc(prompt),
    configure: rpc(async ({ sessionId, agentPreset }) => {
      if (agentPreset !== 'solo' && agentPreset !== 'orchestrated') throw Error('未知运行模式。')
      const chat = await api('chats/' + encodeURIComponent(get(sessionId).id) + '/configuration',
        { orchestrate: agentPreset === 'orchestrated' })
      publish(chat)
      return { agentPreset: chat.orchestrate ? 'orchestrated' : 'solo' }
    }),
    updateQueue: rpc(async ({ sessionId, itemId, action }) => {
      const { kind, content } = action
      if (kind === 'edit' && !content?.every(block => block.type === 'text'))
        throw new RemoteError('session/attachment-invalid', '仅支持纯文本编辑。', { reason: 'QUEUE_EDIT_NON_TEXT' })
      const { errorCode } = await api('chats/' + get(sessionId).id + '/queue/' + encodeURIComponent(itemId),
        { kind, text: content?.map(block => block.text).join('') })
      if (errorCode) throw new RemoteError(errorCode, '队列条目已被处理或本轮无法插话。', { itemId })
      return { accepted: true }
    }),
    list: rpc(() => ({ items: info.chats.map(summary) })),
    projections: rpc(({ sessionId }) => {
      const chat = chats.get(sessionId)
      if (chat) return { kind: 'sequenced', ...projections(chat) }
      for (const parent of chats.values()) {
        const child = parent.subagentCatalog?.find(entry => entry.id === sessionId)
        if (child) return { kind: 'sequenced', asOfSeq: revisions.get(parent.id) ?? parent.updated,
          values: { subagentCatalog: [], subagentTiming: { settledMs: 0,
            ...(child.running ? { active: { since: child.createdAt, through: Math.max(child.createdAt, parent.updated) } }
              : { lastTurnCompleted: child.status === 'completed' }) } } }
      }
      throw Error('会话不可用。')
    }),
    // Follow always supplies the complete durable window, including imported rows.
    page: rpc(() => ({ records: [], hasMore: false })),
    search: rpc(({ query }) => {
      const items = info.chats.filter(c => c.title.toLowerCase().includes(query.toLowerCase()))
      return { items: items.slice(0, 20).map(c => ({ sessionId: c.id, snippet: c.title })), hasMore: items.length > 20 }
    }),
    fork: rpc(async ({ sessionId, atSeq, allowMigration }) => {
      const chat = get(sessionId)
      const id = chat.id
      if (chat.dshHistory) {
        if (!allowMigration || atSeq !== undefined) throw Error('请从旧会话底部压缩后继续。')
        const child = await api('chats/' + encodeURIComponent(id) + '/turns', {
          id: crypto.randomUUID(), text: '', mode: chat.hasContinuation ? 'open-history' : 'compact-history',
          historyModel: chat.model,
        })
        await host.refresh()
        return { sessionId: child.id }
      }
      const turns = atSeq === undefined ? undefined : activity.get(id)?.boundaries.get(atSeq)
      const unavailable = () => new RemoteError('session/fork-unavailable', '没有可分叉的已结束回合。', { sessionId })
      if (atSeq !== undefined && turns === undefined) throw unavailable()
      const child = await api('chats/' + encodeURIComponent(id) + '/fork', { turns })
      if (child.unavailable) throw unavailable()
      await host.refresh()
      return { sessionId: child.id }
    }),
    rename: rpc(async ({ sessionId, title }) => {
      if (!title.trim() || title.length > 160) throw Error('请输入 1 到 160 个字符作为会话名称。')
      const chat = await api('chats/' + get(sessionId).id, { title: title.trim() }, 'PATCH')
      publish(chat)
      return { title: chat.title, seq: chat.updated }
    }),
    interruptToolCall: rpc(async ({ sessionId, callId }) => {
      const chat = chats.get(sessionId) ?? [...chats.values()].find(parent => parent.subagentCatalog?.some(child => child.id === sessionId))
      if (!chat) return { accepted: false }
      const prefix = chat.active + '/'
      if (!chat.active) return { accepted: false }
      if (!callId.startsWith(prefix)) return { accepted: false }
      return api('chats/' + chat.id + '/turns/' + chat.active + '/interrupt', { callId: callId.slice(prefix.length) })
    }),
    cancel: rpc(async ({ sessionId }) => {
      const chat = get(sessionId)
      if (chat.active) await api('chats/' + chat.id + '/turns/' + chat.active + '/cancel', {})
      return { accepted: true }
    }),
  })
}
