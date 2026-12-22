const number = v => Number.isSafeInteger(v) && v >= 0 ? v : null
const id = v => typeof v === 'string' && /^[a-zA-Z0-9_.:/-]{1,256}$/.test(v) ? v : null
export const model = v => typeof v === 'string' && /^[a-zA-Z0-9_.-]{1,96}$/.test(v) ? v : null
export const timestamp = t => new Date(t).toISOString()

export function usage(data) {
  if (!data || typeof data !== 'object') return null
  const result = {}
  for (const name of ['input','cachedInput','cacheWriteInput','output','reasoningOutput','total']) {
    const key = name + 'Tokens'
    const snake = key.replace(/[A-Z]/g, a => '_' + a.toLowerCase())
    result[name] = number(data[snake] ?? data[key])
  }
  return result.input != null && result.output != null ? result : null
}

// Keep correlation keys only in the transient local transport and in memory.
export function projectHook(data) {
  const {hook_event_name: event, kind, attempt_number: attempt} = data ?? {}
  if (!['PreModelRequest','PostModelRequest'].includes(event)) return null
  if (!['sampling','foreground_compaction','background_compaction'].includes(kind)) return null
  if (!number(attempt) || !id(data.thread_id) || !id(data.turn_id) || !id(data.request_id)) return null
  const post = event === 'PostModelRequest'
  if (post && !['completed','failed','cancelled'].includes(data.status)) return null
  return {
    event, kind, attempt, thread: data.thread_id, turn: data.turn_id, request: data.request_id,
    requestedModel: model(data.model), status: post ? data.status : null,
    response: post ? id(data.response_id) : null, usage: post ? usage(data.token_usage) : null
  }
}

export class Ledger {
  #labels = new Map()
  #calls = new Map()
  #observations = new Map()
  #seen = new Set()
  #issues = new Set()
  #alias(prefix, value) {
    if (!value) return null
    const names = this.#labels.get(prefix) ?? new Map()
    if (!names.has(value)) names.set(value, prefix + (names.size + 1))
    this.#labels.set(prefix, names)
    return names.get(value)
  }

  // Report times are receiver observations, never provider generation timestamps.
  ingest(h, time = Date.now()) {
    if (!h) return
    const key = JSON.stringify([h.thread, h.turn, h.request, h.attempt])
    let row = this.#calls.get(key)
    if (!row) {
      row = {
        chat: this.#alias('C',h.thread), turn: this.#alias('T',JSON.stringify([h.thread,h.turn])),
        request: this.#alias('Q',JSON.stringify([h.thread,h.turn,h.request])), attempt: h.attempt, kind: h.kind,
        start: null, end: null, status: 'open', requestedModel: h.requestedModel,
        responseModel: null, response: null, usage: null
      }
      this.#calls.set(key,row)
    }
    if (row.kind !== h.kind || row.requestedModel !== h.requestedModel) this.#issues.add('conflicting-attempt')
    if (h.event === 'PreModelRequest') {
      if (row.start) this.#issues.add('duplicate-start')
      else if (row.end) this.#issues.add('late-start')
      else row.start = timestamp(time)
    } else {
      if (row.end) {
        this.#issues.add('duplicate-end')
        return
      }
      row.end = timestamp(time)
      row.status = h.status
      row.response = this.#alias('R',h.response)
      if (!row.start) this.#issues.add('end-without-start')
      else if (row.start >= row.end) this.#issues.add('nonpositive-interval')
      if (h.response && this.#seen.has(h.response)) this.#issues.add('duplicate-response')
      else {
        if (h.response) this.#seen.add(h.response)
        row.usage = h.usage
      }
      if (h.status === 'completed' && !h.response) this.#issues.add('missing-response-id')
    }
  }

  observeUsage(thread, turn, response, tokens) {
    if (!id(thread) || !id(turn) || !id(response)) return
    const key = this.#alias('R',response)
    const value = {chat: this.#alias('C',thread), turn: this.#alias('T',JSON.stringify([thread,turn])), usage: usage(tokens)}
    if (this.#observations.has(key) && JSON.stringify(this.#observations.get(key)) !== JSON.stringify(value)) {
      this.#issues.add('conflicting-usage')
      return
    }
    this.#observations.set(key, value)
  }

  report() {
    const issues = new Set(this.#issues)
    const calls = Array.from(this.#calls.values(), row => {
      if (!row.end) issues.add('missing-end')
      const other = this.#observations.get(row.response)
      let usageMatch = null
      if (other) {
        usageMatch = !!row.usage && !!other.usage && row.chat === other.chat && row.turn === other.turn &&
          Object.keys(row.usage).every(k => row.usage[k] === other.usage[k])
        if (!usageMatch) issues.add('usage-mismatch')
      }
      return {...row,usageMatch}
    })
    for (const r of this.#observations.keys()) {
      if (!calls.some(c=>c.response === r)) issues.add('unmatched-usage')
    }
    const groups = new Map()
    for (const c of calls) {
      if (c.status !== 'completed' || !c.start || !c.end || !c.response || c.kind !== 'sampling') continue
      const requests = groups.get(c.turn) ?? new Set()
      requests.add(c.request)
      groups.set(c.turn,requests)
    }
    return {
      calls, issues: [...issues],
      linkedMultiple: issues.size === 0 && [...groups.values()].some(requests => requests.size >= 2),
      linkedCancellation: issues.size === 0 && calls.some(c=>c.status === 'cancelled' && c.start && c.end)
    }
  }
}
