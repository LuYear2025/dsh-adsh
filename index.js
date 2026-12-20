/**
 * ADSH (Ask DeepSeek Harness) — Host half.
 *
 * The Host owns:
 *  - the model catalog from DSH's own configuration (never its own API keys),
 *  - the ADSH mode switch (spawns/stops the Windows overlay helper),
 *  - one ADSH question: screenshot attachment, web-search tool loop,
 *    streaming deltas forwarded to the helper, per-question token budget.
 *
 * HTTP routes under /adsh are the small bridge used by the Client half.
 */
import { spawn } from 'node:child_process'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { readFile, unlink } from 'node:fs/promises'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import path from 'node:path'
import readline from 'node:readline'

const PKG_DIR = path.dirname(fileURLToPath(import.meta.url))
const HELPER_EXE = path.join(PKG_DIR, 'helper', 'AdshHelper.exe')
const SETTINGS_FILE = path.join(process.env.DSH_HOME || PKG_DIR, 'data', 'adsh', 'settings.json')

const DEFAULT_SETTINGS = {
  accentColor: '#8CE9E4',
  autoSend: true,
  marqueeMs: 1500,
  showHints: true,
}

function normalizeSettings(input, base) {
  const s = { ...base }
  if (input && typeof input === 'object') {
    if (typeof input.accentColor === 'string' && /^#[0-9a-fA-F]{6}$/.test(input.accentColor)) s.accentColor = input.accentColor.toUpperCase()
    if (typeof input.autoSend === 'boolean') s.autoSend = input.autoSend
    if (typeof input.showHints === 'boolean') s.showHints = input.showHints
    const ms = Number(input.marqueeMs)
    if (Number.isFinite(ms) && ms >= 300 && ms <= 10000) s.marqueeMs = Math.round(ms)
  }
  return s
}

function loadSettings(configSettings) {
  let base = normalizeSettings(configSettings, DEFAULT_SETTINGS)
  try {
    if (existsSync(SETTINGS_FILE)) {
      const raw = JSON.parse(readFileSync(SETTINGS_FILE, 'utf8'))
      base = normalizeSettings(raw, base)
    }
  } catch {}
  return base
}

function saveSettings(settings) {
  try {
    mkdirSync(path.dirname(SETTINGS_FILE), { recursive: true })
    writeFileSync(SETTINGS_FILE, JSON.stringify(settings, null, 2), 'utf8')
  } catch {}
}

const DEFAULT_COMMANDS = {
  adst: '帮我核验一下真实性',
  adsr: '帮我解释一下',
}

// The three models requested by the user; matched against DSH's own catalog.
// Anything not configured in DSH simply is not offered.
const PREFERRED_MODELS = [
  { label: 'DeepSeek V4.1 Flash High', provider: /(deepseek)/i, model: /(flash)/i, effort: /(^|\b)high(\b|$)/i },
  { label: 'ChatGPT 6.2 sol', provider: /(openai|chatgpt|codex|gpt)/i, model: /(6\.2|sol)/i },
  { label: 'Claude Sonnet 5.5', provider: /(anthropic|claude)/i, model: /(sonnet)/i },
]

const BASE_SYSTEM_PROMPT = [
  '你是 ADSH（Ask DeepSeek Harness）助手。用户会在任意应用中输入指令并框选屏幕截图向你提问，你需要根据截图内容作答。',
  '规则：',
  '1. 默认先使用 web_search 工具联网搜索核实（必要时用 web_fetch 读取网页正文），再给出回答；回答中列出参考来源链接。',
  '2. 用简洁、清晰的中文回答。',
  '3. 如果 web_search 没有返回任何结果、web_fetch 没有读到有效内容，或搜索没有找到可靠信息，直接回答「无法确认」，不要猜测或编造。截图内容模糊、无法辨认时也回答「无法确认」。',
].join('\n')

const WEB_TOOLS = [
  {
    name: 'web_search',
    description: 'Search the web for current information. Use this to verify facts before answering.',
    parameters: {
      type: 'object',
      properties: {
        query: { type: 'string', description: 'Search keywords' },
        maxResults: { type: 'integer', minimum: 1, maximum: 10, description: 'How many results to return (default 5)' },
      },
      required: ['query'],
      additionalProperties: false,
    },
  },
  {
    name: 'web_fetch',
    description: 'Fetch and read the text of one web page by URL.',
    parameters: {
      type: 'object',
      properties: { url: { type: 'string', description: 'Absolute http(s) URL' } },
      required: ['url'],
      additionalProperties: false,
    },
  },
]

export const inject = ['webServer']

export function apply(ctx, rawConfig) {
  const config = rawConfig && typeof rawConfig === 'object' ? rawConfig : {}
  const tokenLimit = Number.isFinite(Number(config.tokenLimit)) && Number(config.tokenLimit) > 0
    ? Number(config.tokenLimit)
    : 10_000_000
  const commands = { ...DEFAULT_COMMANDS, ...(config.commands && typeof config.commands === 'object' ? config.commands : {}) }
  const settings = loadSettings(config.settings)

  const log = (...args) => { try { console.log('[adsh]', ...args) } catch {} }

  let enabled = config.enabled === true
  let helperProc = null
  let helperReady = false
  let modelOptions = []
  let selectedKey = typeof config.defaultModelKey === 'string' ? config.defaultModelKey : null
  let activeRun = null
  let refreshing = false
  let pendingRefresh = false
  let refreshPromise = null
  let pendingRefreshTimer = null
  let retryTimer = null

  // ---------------------------------------------------------------- helper I/O

  const sendHelper = (obj) => {
    if (!helperProc || !helperProc.stdin || !helperProc.stdin.writable) return
    try { helperProc.stdin.write(JSON.stringify(obj) + '\n') } catch (e) { log('sendHelper failed', e?.message ?? e) }
  }

  function refreshModelsAndConfigure() {
    if (refreshing) { pendingRefresh = true; return refreshPromise || Promise.resolve() }
    refreshing = true
    refreshPromise = _refreshModelsAndConfigureImpl()
    return refreshPromise
  }

  async function _refreshModelsAndConfigureImpl() {
    try {
      const mc = ctx.get('modelController')
      if (!mc || typeof mc.catalog !== 'function') throw new Error('DSH 模型目录服务不可用')
      const catalog = await mc.catalog()
      const flat = []
      for (const group of catalog?.groups ?? []) {
        for (const m of group.models ?? []) flat.push({ group, m })
      }
      const options = []
      const seen = new Set()
      for (const pref of PREFERRED_MODELS) {
        const hit = flat.find(({ group, m }) => {
          const providerText = `${group.id} ${group.name}`.toLowerCase()
          const modelText = `${m.id} ${m.name}`.toLowerCase()
          return pref.provider.test(providerText) && pref.model.test(modelText)
        })
        if (!hit) continue
        const { group, m } = hit
        let effort = undefined
        const efforts = m.reasoning?.efforts ?? []
        if (efforts.length > 0) {
          if (pref.effort) {
            const e = efforts.find((x) => pref.effort.test(`${x.id} ${x.name}`))
            if (e) effort = e.id
          }
          if (!effort && m.reasoning?.defaultEffort) effort = m.reasoning.defaultEffort
        }
        const key = `${group.id}|${m.id}|${effort ?? ''}`
        if (seen.has(key)) continue
        seen.add(key)
        options.push({ key, label: pref.label, provider: group.id, providerName: group.name, model: m.id, name: m.name, effort })
      }
      for (const { group, m } of flat) {
        const efforts = m.reasoning?.efforts ?? []
        const effort = efforts.length > 0 ? (m.reasoning?.defaultEffort ?? undefined) : undefined
        const key = `${group.id}|${m.id}|${effort ?? ''}`
        if (seen.has(key)) continue
        seen.add(key)
        options.push({ key, label: `${group.name} · ${m.name}`, provider: group.id, providerName: group.name, model: m.id, name: m.name, effort })
      }
      modelOptions = options
      if (!selectedKey || !modelOptions.some((o) => o.key === selectedKey)) {
        const configured = typeof config.defaultModelKey === 'string' ? options.find((o) => o.key === config.defaultModelKey) : null
        const def = catalog?.default
        const defKey = def ? `${def.provider}|${def.model}|${def.reasoningEffort ?? ''}` : null
        selectedKey = configured?.key ?? (defKey && options.some((o) => o.key === defKey) ? defKey : null) ?? options[0]?.key ?? null
      }
      sendHelper({
        type: 'configure',
        models: modelOptions.map((o) => ({ key: o.key, label: o.label })),
        selectedKey,
        tokenLimit,
        settings,
      })
    } catch (e) {
      const message = e?.message ?? String(e)
      log('catalog failed:', message)
      sendHelper({ type: 'configure', models: [], selectedKey: null, tokenLimit, settings, error: message })
      if (helperReady && !retryTimer) {
        retryTimer = setTimeout(() => { retryTimer = null; if (helperReady) refreshModelsAndConfigure() }, 3000)
      }
    } finally {
      refreshing = false
      refreshPromise = null
      if (pendingRefresh) {
        pendingRefresh = false
        if (pendingRefreshTimer) clearTimeout(pendingRefreshTimer)
        pendingRefreshTimer = setTimeout(() => { pendingRefreshTimer = null; if (helperReady) refreshModelsAndConfigure() }, 100)
      }
    }
  }

  function startHelper() {
    if (helperProc) return
    if (!existsSync(HELPER_EXE)) { log('helper exe missing:', HELPER_EXE); return }
    const proc = spawn(HELPER_EXE, [], {
      windowsHide: true,
      stdio: ['pipe', 'pipe', 'pipe'],
    })
    helperProc = proc
    helperReady = false
    const rl = readline.createInterface({ input: proc.stdout })
    rl.on('line', (line) => {
      const text = line.trim()
      if (!text) return
      let msg
      try { msg = JSON.parse(text) } catch { log('bad helper output:', text.slice(0, 200)); return }
      handleHelperEvent(msg)
    })
    proc.stderr.on('data', (d) => { const t = String(d).trim(); if (t) log('helper stderr:', t.slice(0, 500)) })
    proc.on('error', (e) => {
      log('helper spawn error:', e?.message ?? e)
      if (helperProc === proc) { helperProc = null; helperReady = false }
    })
    proc.on('exit', (code) => {
      log('helper exited:', code)
      if (helperProc === proc) { helperProc = null; helperReady = false }
      if (activeRun) { activeRun.abortedByUser = true; activeRun.controller.abort() }
      if (retryTimer) { clearTimeout(retryTimer); retryTimer = null }
    })
  }

  function stopHelper() {
    const proc = helperProc
    helperProc = null
    helperReady = false
    if (retryTimer) { clearTimeout(retryTimer); retryTimer = null }
    if (pendingRefreshTimer) { clearTimeout(pendingRefreshTimer); pendingRefreshTimer = null }
    if (activeRun) { activeRun.abortedByUser = true; activeRun.controller.abort() }
    if (proc) {
      try { if (proc.stdin) proc.stdin.end() } catch {}
      try { proc.kill() } catch {}
    }
  }

  function handleHelperEvent(msg) {
    switch (msg?.type) {
      case 'ready':
        helperReady = true
        refreshModelsAndConfigure()
        break
      case 'trigger':
        log('trigger', msg.command)
        break
      case 'query':
        void handleQuery(msg)
        break
      case 'capture-cancelled':
        log('capture cancelled')
        break
      case 'abort': {
        const run = activeRun
        if (run) { run.abortedByUser = true; run.controller.abort() }
        break
      }
      case 'model':
        if (typeof msg.key === 'string' && modelOptions.some((o) => o.key === msg.key)) {
          selectedKey = msg.key
          log('model selected:', msg.key)
        }
        break
      case 'log':
        log('helper:', msg.message)
        break
      default:
        break
    }
  }

  // ---------------------------------------------------------------- model run

  async function ensureModels() {
    if (modelOptions.length > 0) return
    await refreshModelsAndConfigure()
  }

  async function executeTool(web, call, run, option) {
    let args = {}
    try { args = JSON.parse(call.arguments || '{}') || {} } catch { args = {} }
    try {
      if (call.name === 'web_search') {
        const query = String(args.query ?? '').trim()
        if (!query) return { text: 'web_search 参数错误：缺少 query', isError: true }
        if (run.sendStatus) run.sendStatus('搜索中…')
        const maxResults = Math.min(10, Math.max(1, Number(args.maxResults) || 5))
        const res = await web.search({ query, maxResults, llmProvider: option.provider }, run.controller.signal)
        const sources = Array.isArray(res?.sources) ? res.sources : []
        if (sources.length === 0 && !res?.content) {
          if (run.sendStatus) run.sendStatus('生成中…')
          return { text: `搜索「${query}」没有返回任何结果。请直接回答：无法确认。不要猜测或编造，也不要仅凭已有知识作答。`, isError: false }
        }
        const lines = [`搜索「${query}」：共 ${sources.length} 条结果`]
        sources.forEach((s, i) => {
          lines.push(`\n[${i + 1}] ${s.title || '(无标题)'}`)
          lines.push(`URL: ${s.url || ''}`)
          const sn = s.snippet || s.summary
          if (sn) lines.push(`摘要: ${String(sn).slice(0, 800)}`)
          if (s.publishedAt) lines.push(`时间: ${s.publishedAt}`)
        })
        if (res?.content) lines.push(`\n搜索内容摘要：\n${String(res.content).slice(0, 4000)}`)
        if (run.sendStatus) run.sendStatus('生成中…')
        return { text: lines.join('\n').slice(0, 16000), isError: false }
      }
      if (call.name === 'web_fetch') {
        const url = String(args.url ?? '').trim()
        if (!url) return { text: 'web_fetch 参数错误：缺少 url', isError: true }
        if (run.sendStatus) run.sendStatus('读取中…')
        const r = await web.fetch({ url }, run.controller.signal)
        const body = String(r?.body?.content ?? '')
        if (!body.trim() || (r && typeof r.statusCode === 'number' && r.statusCode >= 400)) {
          return { text: `读取 ${url} 未获得有效内容。若没有其它可靠来源，请直接回答：无法确认。`, isError: false }
        }
        return { text: `URL: ${r?.url ?? url}\nHTTP ${r?.statusCode ?? '?'}\n${body.slice(0, 12000)}`, isError: false }
      }
      return { text: `未知工具：${call.name}`, isError: true }
    } catch (e) {
      return { text: `工具 ${call.name} 执行失败：${e?.message ?? String(e)}`, isError: true }
    }
  }

  async function handleQuery(msg) {
    const command = String(msg.command || '')
    const imagePath = String(msg.imagePath || '')
    if (activeRun) activeRun.controller.abort()
    const runId = randomUUID()
    const controller = new AbortController()
    const run = { id: runId, controller, abortedByUser: false, tokens: 0 }
    activeRun = run
    // Coalesce stream deltas: one IPC line per ~70 ms instead of one per token.
    run.pendingText = ''
    run.flushTimer = null
    run.lastStatus = ''
    run.flushText = () => {
      if (run.flushTimer) { clearTimeout(run.flushTimer); run.flushTimer = null }
      if (!run.pendingText) return
      const text = run.pendingText
      run.pendingText = ''
      sendHelper({ type: 'stream-delta', requestId: runId, text })
    }
    run.queueText = (text) => {
      if (!text) return
      run.pendingText += text
      if (run.flushTimer) return
      run.flushTimer = setTimeout(() => { run.flushTimer = null; run.flushText() }, 70)
    }
    run.sendStatus = (status) => {
      if (!status || run.lastStatus === status) return
      run.lastStatus = status
      run.flushText()
      sendHelper({ type: 'stream-status', requestId: runId, status, tokens: run.tokens, limit: tokenLimit })
    }
    const finishRun = (reason, message) => {
      if (run.flushText) run.flushText()
      if (activeRun !== run) return
      activeRun = null
      sendHelper({ type: 'stream-end', requestId: runId, reason, message: message || '', tokens: run.tokens, limit: tokenLimit })
    }
    try {
      const llm = ctx.get('llm')
      const attachments = ctx.get('attachments')
      if (!llm || typeof llm.stream !== 'function') throw new Error('当前环境没有可用的模型服务（llm）')
      if (!attachments || typeof attachments.saveImage !== 'function') throw new Error('当前环境没有附件服务，无法接收截图')
      await ensureModels()
      const option = modelOptions.find((o) => o.key === selectedKey) || modelOptions[0]
      sendHelper({ type: 'stream-start', requestId: runId, modelLabel: option?.label ?? '' })
      if (!option) throw new Error('没有可用的模型：请先在 DSH 设置中配置模型 API')
      if (!imagePath) throw new Error('没有收到截图路径')
      let buf
      try { buf = await readFile(imagePath) } catch (e) { throw new Error('读取截图失败：' + (e?.message ?? String(e))) }
      unlink(imagePath).catch(() => {})
      if (!buf || buf.length === 0) throw new Error('截图为空，请重试')
      const ref = await attachments.saveImage({ data: new Uint8Array(buf), mediaType: 'image/png', name: 'adsh-screenshot.png' })
      let info = null
      try { info = await llm.resolveModelInfo(option.provider, option.model, controller.signal) } catch {}
      const mods = info?.inputModalities
      if (Array.isArray(mods) && mods.length > 0 && !mods.includes('image')) {
        throw new Error(`当前模型「${option.label}」不支持读取图片，请在悬浮窗切换支持图片的模型`)
      }
      const web = ctx.get('web')
      const webAvailable = Boolean(web && typeof web.search === 'function')
      let systemPrompt = BASE_SYSTEM_PROMPT
      if (!webAvailable) systemPrompt += '\n注意：当前环境无法使用联网搜索工具，无法核实截图内容，请直接回答：无法确认。'
      const commandPrompt = commands[command] || DEFAULT_COMMANDS[command] || (command ? `请处理指令 /${command}` : '请分析这张截图')
      const userText = `${commandPrompt}（内容见截图）。请先联网搜索，再回答。`
      const messages = [{
        role: 'user',
        content: [
          { type: 'text', text: userText },
          { type: 'image', attachment: ref },
        ],
      }]
      const MAX_ROUNDS = 8
      let finalReason = 'done'
      let finalMessage = ''
      for (let round = 0; round < MAX_ROUNDS; round++) {
        if (controller.signal.aborted) break
        run.sendStatus(round === 0 ? '生成中…' : '整理回答中…')
        const opts = {
          provider: option.provider,
          model: option.model,
          messages,
          system: systemPrompt,
          signal: controller.signal,
        }
        if (option.effort) opts.reasoningEffort = option.effort
        if (webAvailable) opts.tools = WEB_TOOLS
        const blocks = []
        const deltaCalls = new Map()
        let finishReason = null
        let limitHit = false
        try {
          for await (const chunk of llm.stream(opts)) {
            if (controller.signal.aborted) break
            if (!chunk || typeof chunk !== 'object') continue
            switch (chunk.type) {
              case 'text-delta':
                if (chunk.text) run.queueText(chunk.text)
                break
              case 'tool-call-delta': {
                const cur = deltaCalls.get(chunk.id) || { id: chunk.id, name: '', arguments: '' }
                if (chunk.name) cur.name = chunk.name
                cur.arguments += chunk.argumentsDelta || ''
                deltaCalls.set(chunk.id, cur)
                break
              }
              case 'block-end':
                if (chunk.block) blocks.push(chunk.block)
                break
              case 'usage': {
                const u = chunk.usage || {}
                const t = Number(u.totalTokens ?? ((u.inputTokens || 0) + (u.outputTokens || 0))) || 0
                run.tokens += t
                sendHelper({ type: 'stream-usage', requestId: runId, tokens: run.tokens, limit: tokenLimit })
                if (run.tokens >= tokenLimit) { limitHit = true; controller.abort() }
                break
              }
              case 'finish':
                finishReason = chunk.reason || null
                break
              default:
                break
            }
            if (limitHit) break
          }
        } catch (e) {
          if (!controller.signal.aborted) throw e
        }
        if (limitHit) {
          finalReason = 'limit'
          finalMessage = `已达到单次提问的 token 上限（${tokenLimit.toLocaleString()}）`
          break
        }
        if (controller.signal.aborted) { finalReason = 'aborted'; break }
        if (finishReason && finishReason.kind === 'error') throw new Error(finishReason.failure?.message || '模型调用失败')
        if (finishReason && finishReason.kind === 'aborted') { finalReason = 'aborted'; break }
        let contentBlocks = blocks.filter((b) => (b.type === 'text' && b.text) || b.type === 'tool-call')
        let toolCalls = contentBlocks.filter((b) => b.type === 'tool-call')
        if (toolCalls.length === 0 && blocks.length === 0 && deltaCalls.size > 0) {
          toolCalls = [...deltaCalls.values()].map((c) => ({ type: 'tool-call', id: c.id, name: c.name, arguments: c.arguments }))
          contentBlocks = contentBlocks.concat(toolCalls)
        }
        if (toolCalls.length === 0) { finalReason = 'done'; break }
        if (!webAvailable) {
          finalReason = 'done'
          finalMessage = '模型请求了联网工具，但当前环境未启用联网搜索服务'
          break
        }
        messages.push({
          id: randomUUID(),
          role: 'assistant',
          content: contentBlocks,
          source: { kind: 'model', provider: option.provider, model: option.model },
        })
        for (const call of toolCalls) {
          if (controller.signal.aborted) break
          const exec = await executeTool(web, call, run, option)
          const toolMsg = {
            id: randomUUID(),
            role: 'tool',
            toolCallId: call.id,
            source: { kind: 'tool', callId: call.id },
            content: [{ type: 'text', text: exec.text }],
          }
          if (exec.isError) toolMsg.isError = true
          messages.push(toolMsg)
        }
        if (controller.signal.aborted) { finalReason = 'aborted'; break }
        if (round === MAX_ROUNDS - 1) { finalReason = 'done'; finalMessage = '已达到工具调用轮数上限' }
      }
      if (controller.signal.aborted && finalReason === 'done') finalReason = 'aborted'
      finishRun(finalReason, finalMessage)
    } catch (e) {
      const aborted = run.abortedByUser || controller.signal.aborted
      const message = e?.message ?? String(e)
      if (!aborted) log('run error:', message)
      finishRun(aborted ? 'aborted' : 'error', aborted ? '' : message)
    }
  }

  // ---------------------------------------------------------------- HTTP bridge

  function sendJson(res, status, data) {
    try {
      res.writeHead(status, { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' })
      res.end(JSON.stringify(data))
    } catch {}
  }

  async function readJsonBody(req) {
    let text = ''
    for await (const chunk of req) {
      text += typeof chunk === 'string' ? chunk : chunk.toString('utf8')
      if (text.length > 1_000_000) throw new Error('request body too large')
    }
    if (!text.trim()) return {}
    const value = JSON.parse(text)
    return value && typeof value === 'object' ? value : {}
  }

  function statePayload() {
    return {
      ok: true,
      enabled,
      helperReady,
      helperRunning: Boolean(helperProc),
      models: modelOptions.map((o) => ({ key: o.key, label: o.label })),
      selectedKey,
      tokenLimit,
      settings,
      active: activeRun ? { id: activeRun.id, tokens: activeRun.tokens } : null,
    }
  }

  async function handleRoute(req, res) {
    const pathname = new URL(req.url || '/', 'http://localhost').pathname
    if (pathname === '/adsh/state' && req.method === 'GET') return sendJson(res, 200, statePayload())
    if (pathname === '/adsh/mode' && req.method === 'POST') {
      let body
      try { body = await readJsonBody(req) } catch (e) { return sendJson(res, 400, { ok: false, error: e?.message ?? 'bad request' }) }
      enabled = body.enabled === true
      if (enabled) startHelper(); else stopHelper()
      return sendJson(res, 200, statePayload())
    }
    if (pathname === '/adsh/models' && req.method === 'POST') {
      if (!helperReady) return sendJson(res, 409, { ok: false, error: 'ADSH 模式尚未开启或助手未就绪' })
      await refreshModelsAndConfigure()
      return sendJson(res, 200, statePayload())
    }
    if (pathname === '/adsh/settings' && req.method === 'POST') {
      let body
      try { body = await readJsonBody(req) } catch (e) { return sendJson(res, 400, { ok: false, error: e?.message ?? 'bad request' }) }
      const next = normalizeSettings(body, settings)
      Object.assign(settings, next)
      saveSettings(settings)
      sendHelper({ type: 'settings', settings })
      return sendJson(res, 200, statePayload())
    }
    if (pathname === '/adsh/preview' && req.method === 'POST') {
      if (!helperReady) return sendJson(res, 409, { ok: false, error: 'ADSH 模式尚未开启或助手未就绪' })
      sendHelper({ type: 'preview' })
      return sendJson(res, 200, statePayload())
    }
    return sendJson(res, 404, { ok: false, error: 'not found' })
  }

  ctx.effect(() => {
    const routeDisposer = ctx.webServer.register({
      kind: 'prefix',
      path: '/adsh',
      auth: 'anonymous',
      handler: (req, res) => { handleRoute(req, res).catch((e) => { log('route error:', e?.message ?? e); sendJson(res, 500, { ok: false, error: e?.message ?? String(e) }) }) },
    })
    if (enabled) startHelper()
    return () => {
      try { routeDisposer() } catch {}
      if (retryTimer) { clearTimeout(retryTimer); retryTimer = null }
      if (pendingRefreshTimer) { clearTimeout(pendingRefreshTimer); pendingRefreshTimer = null }
      if (activeRun) { activeRun.abortedByUser = true; activeRun.controller.abort() }
      stopHelper()
    }
  })
}
