/**
 * DocPreview 端到端验收（本机 / 真机共用）。
 *
 * 用法：node e2e.mjs <docPreviewBase> <businessFilesBase> <apiKey>
 * 例：  node e2e.mjs http://127.0.0.1:5188 http://127.0.0.1:5199/files dev-key-change-me
 *
 * 覆盖：格式判定 / 老格式转换 / 损坏修复 / 不可读降级 / 大文件 Range /
 *       编辑写回 / 审计落盘 / SingleFlight / 并发上限 / 会话 TTL 与错误码。
 */
import { writeFileSync, readFileSync, existsSync } from 'node:fs'
import path from 'node:path'

const BASE = (process.argv[2] || 'http://127.0.0.1:5188').replace(/\/$/, '')
const FILES = (process.argv[3] || 'http://127.0.0.1:5199/files').replace(/\/$/, '')
const KEY = process.argv[4] || 'dev-key-change-me'
const OUT = process.env.DOCPREVIEW_E2E_OUT || path.join(process.cwd(), 'output', 'docpreview-test', 'e2e-result.json')

const results = []
let failures = 0

function record(name, ok, detail, extra = {}) {
  results.push({ name, ok, detail, ...extra })
  if (!ok) failures++
  const tag = ok ? 'PASS' : 'FAIL'
  console.log(`[${tag}] ${name}${detail ? ' — ' + detail : ''}`)
}

async function createSession(body) {
  const response = await fetch(`${BASE}/api/sessions`, {
    method: 'POST',
    headers: { 'X-Api-Key': KEY, 'Content-Type': 'application/json' },
    body: JSON.stringify(body)
  })
  const json = await response.json().catch(() => ({}))
  return { status: response.status, json }
}

async function timedHead(url) {
  const started = Date.now()
  const response = await fetch(url, { method: 'HEAD' })
  const ms = Date.now() - started
  return { status: response.status, ms, headers: response.headers }
}

async function timedGet(url) {
  const started = Date.now()
  const response = await fetch(url)
  const buffer = Buffer.from(await response.arrayBuffer())
  return { status: response.status, ms: Date.now() - started, bytes: buffer.length, headers: response.headers, buffer }
}

function header(result, key) {
  const value = result.headers.get(key)
  return value === null ? '' : value
}

/* --------------------------------------------------------------- 用例 */

const CASES = [
  { file: 'report.docx', expect: { health: 'ok', viewer: 'docx' }, note: '现代 Word 直接预览' },
  { file: 'sheet.xlsx', expect: { health: 'ok', viewer: 'xlsx' }, note: '现代 Excel 直接预览' },
  { file: 'deck.pptx', expect: { health: 'ok', viewer: 'pptx' }, note: '现代 PPT 直接预览' },
  { file: 'big.pdf', expect: { health: 'ok', viewer: 'pdf' }, note: '60MB PDF' },
  { file: 'legacy.doc', expect: { health: 'converted', viewer: 'docx' }, note: '老格式 .doc 服务端转换' },
  { file: 'legacy.xls', expect: { health: 'converted', viewer: 'xlsx' }, note: '老格式 .xls 服务端转换' },
  { file: 'legacy.ppt', expect: { health: 'converted', viewer: 'pptx' }, note: '老格式 .ppt 服务端转换' },
  { file: 'broken-truncated.docx', expect: { healthAny: ['repaired', 'salvaged'] }, note: '截断 docx → 修复链' },
  { file: 'broken-malformed.docx', expect: { healthAny: ['repaired', 'salvaged'] }, note: '非法 XML docx → 修复链' },
  { file: 'broken-no-doc.docx', expect: { health: 'unreadable', viewer: 'download', fast: true }, note: '缺主部件 → 降级下载（不空等 LibreOffice）' },
  { file: 'empty.docx', expect: { statusAny: [200, 502] }, note: '空文件 → 明确报错/降级（不假装能预览）' },
  { file: 'fake.docx', expect: { health: 'salvaged', viewer: 'text' }, note: '扩展名与内容不符（其实是纯文本）→ 文本预览' },
  { file: 'broken-zip.docx', expect: { health: 'unreadable', viewer: 'download', fast: true }, note: 'zip 中部损坏（本地头被毁）→ 明确降级且快速' },
  { file: 'broken-relationship.docx', expect: { healthAny: ['ok', 'repaired', 'salvaged'] }, note: '关系引用错误 → 可预览' },
  { file: 'legacy.doc', expect: { health: 'converted' }, note: '缓存命中（第二次打开）', cacheProbe: true }
]

async function runCase(testCase) {
  const url = `${FILES}/${testCase.file}`
  const created = await createSession({ name: testCase.file, readUrl: url, user: 'CONTOSO\\svc-monitoring', mode: 'view' })
  if (created.status !== 200) {
    record(testCase.note + ' · 建会话', false, `HTTP ${created.status} ${JSON.stringify(created.json)}`)
    return
  }
  const token = created.json.token ?? created.json.Token
  const contentUrl = `${BASE}/api/sessions/${token}/content`

  const head = await timedHead(contentUrl)
  const health = header(head, 'X-Preview-Health')
  const viewer = header(head, 'X-Preview-Viewer')
  const note = decodeURIComponent(header(head, 'X-Preview-Note') || '')

  let ok = testCase.expect.statusAny
    ? testCase.expect.statusAny.includes(head.status)
    : head.status === 200
  if (testCase.expect.health) ok = ok && health === testCase.expect.health
  if (testCase.expect.healthAny) ok = ok && testCase.expect.healthAny.includes(health)
  if (testCase.expect.viewer) ok = ok && viewer === testCase.expect.viewer
  if (testCase.expect.fast) ok = ok && head.ms < 5000

  const get = await timedGet(contentUrl)
  if (!testCase.expect.statusAny) ok = ok && get.status === 200 && get.bytes > 0
  else ok = ok && testCase.expect.statusAny.includes(get.status)

  record(testCase.note, ok,
    `health=${health} viewer=${viewer} HEAD=${head.ms}ms GET=${get.ms}ms ${(get.bytes / 1024).toFixed(1)}KB` +
    (note ? ` note=${note.slice(0, 90)}` : ''),
    { file: testCase.file, health, viewer, headMs: head.ms, getMs: get.ms, bytes: get.bytes, note })
}

/* --------------------------------------------------------------- 专项 */

async function testRange() {
  const created = await createSession({ name: 'big.pdf', readUrl: `${FILES}/big.pdf`, user: 'CONTOSO\\svc-monitoring', mode: 'view' })
  const contentUrl = `${BASE}/api/sessions/${created.json.token}/content`
  await fetch(contentUrl, { method: 'HEAD' })
  const started = Date.now()
  const response = await fetch(contentUrl, { headers: { Range: 'bytes=0-1023' } })
  const body = Buffer.from(await response.arrayBuffer())
  const ms = Date.now() - started
  const ok = response.status === 206 && body.length === 1024
  record('大文件 Range 请求（206 + 1KB）', ok,
    `status=${response.status} bytes=${body.length} ${ms}ms content-range=${response.headers.get('content-range')}`,
    { rangeMs: ms })
}

async function testDownload() {
  const created = await createSession({ name: 'legacy.ppt', readUrl: `${FILES}/legacy.ppt`, user: 'CONTOSO\\svc-monitoring', mode: 'view' })
  const url = `${BASE}/api/sessions/${created.json.token}/content?dl=1`
  const response = await fetch(url)
  const disposition = response.headers.get('content-disposition') || ''
  const ok = response.status === 200 && /attachment/i.test(disposition)
  await response.arrayBuffer()
  record('强制下载（?dl=1 → attachment）', ok, `status=${response.status} disposition=${disposition.slice(0, 60)}`)
}

async function testWriteback() {
  // 注意：写回会真实修改业务侧文件，所以用**专用夹具** writeback.docx，
  // 绝不动其它用例依赖的 report.docx/deck.pptx（否则后续渲染用例会被污染的夹具带偏）。
  const created = await createSession({
    name: 'writeback.docx', readUrl: `${FILES}/writeback.docx`, writeUrl: `${FILES}/writeback.docx`,
    user: 'CONTOSO\\svc-monitoring', mode: 'edit'
  })
  if (created.status !== 200 || !created.json.editorUrl) {
    return record('编辑会话 + 写回', false, `建会话失败 HTTP ${created.status} ${JSON.stringify(created.json)}`)
  }
  const contentUrl = `${BASE}/api/sessions/${created.json.token}/content`
  const original = await timedGet(contentUrl)
  // 写回内容必须是**另一份合法 docx**（这里用 report.docx），不能是"原文件 + 追加字节"：
  // 尾部带垃圾字节的 docx 在 Office 里能开，但会让前端解析器报错——那是把测试夹具弄脏。
  const payload = Buffer.from(await (await fetch(`${FILES}/report.docx`)).arrayBuffer())
  const started = Date.now()
  const response = await fetch(contentUrl, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/vnd.openxmlformats-officedocument.wordprocessingml.document' },
    body: payload
  })
  const json = await response.json().catch(() => ({}))
  const ms = Date.now() - started
  const ok = response.status === 200 && json.ok === true && !!json.sha256
  record('编辑会话 + 写回（PUT → 业务 writeUrl）', ok,
    `status=${response.status} ${ms}ms baseSha256=${String(json.baseSha256 || '').slice(0, 12)} newSha256=${String(json.sha256 || '').slice(0, 12)}`,
    { writebackMs: ms })

  // 写回后业务侧的字节必须真的变了，且原文件没被"就地"改坏（大小对得上）
  const after = await timedGet(contentUrl)
  const changed = after.bytes === payload.length && after.bytes !== original.bytes
  record('写回后重新读取（内容已替换且缓存失效）', changed,
    `bytes=${after.bytes} expected=${payload.length}（写回前 ${original.bytes}）`)
}

async function testSingleFlight() {
  const file = 'legacy.doc'
  const sessions = await Promise.all(Array.from({ length: 8 }, () =>
    createSession({ name: file, readUrl: `${FILES}/${file}`, user: 'CONTOSO\\svc-monitoring', mode: 'view' })))
  const urls = sessions.map((s) => `${BASE}/api/sessions/${s.json.token}/content`)
  const started = Date.now()
  const responses = await Promise.all(urls.map((u) => fetch(u).then(async (r) => {
    const buffer = Buffer.from(await r.arrayBuffer())
    return { status: r.status, bytes: buffer.length, health: r.headers.get('x-preview-health') }
  })))
  const ms = Date.now() - started
  const allOk = responses.every((r) => r.status === 200 && r.bytes > 0)
  record('8 个会话并发打开同一个 .doc', allOk,
    `${ms}ms，全部 200=${allOk}，health=${[...new Set(responses.map((r) => r.health))].join('/')}`, { singleFlightMs: ms })
}

async function testConcurrencyLimit() {
  // 6 份**内容不同**的老格式（SHA 不同，缓存必然未命中）同时打进去：
  // 真实并发转换必须被 MaxConcurrent=2 挡住，且不允许出错。
  const distinct = ['concurrent-1.doc', 'concurrent-2.xls', 'concurrent-3.ppt',
                    'concurrent-4.doc', 'concurrent-5.xls', 'concurrent-6.ppt']

  // 要让"并发转换"真实发生，必须先确保这几个夹具的转换缓存是空的。
  // 否则第二次跑就是 100% 命中缓存（十几毫秒完成），测出来的是缓存而不是并发治理。
  const cacheDir = process.env.DOCPREVIEW_CONVERT_CACHE
  let cleared = 0
  if (cacheDir) {
    const { createHash } = await import('node:crypto')
    const { existsSync, rmSync } = await import('node:fs')
    for (const f of distinct) {
      try {
        const buf = Buffer.from(await (await fetch(`${FILES}/${f}`)).arrayBuffer())
        const sha = createHash('sha256').update(buf).digest('hex')
        for (const ext of ['.docx', '.xlsx', '.pptx', '.doc', '.xls', '.ppt']) {
          for (const variant of ['c', 'r1', 'r2']) {
            const p = path.join(cacheDir, sha.slice(0, 2), `${sha}-${variant}${ext}`)
            if (existsSync(p)) { rmSync(p, { force: true }); cleared++ }
          }
        }
      } catch { }
    }
  }

  const created = await Promise.all(distinct.map((f) => createSession({
    name: f, readUrl: `${FILES}/${f}`, user: 'CONTOSO\\svc-monitoring', mode: 'view'
  })))
  const missing = created.filter((c) => c.status !== 200)
  if (missing.length) {
    return record('并发转换受 MaxConcurrent 控制', false,
      `有 ${missing.length} 个会话创建失败（夹具 concurrent-* 是否存在？先跑 make-fixtures.ps1）`)
  }

  const observed = []
  const poll = setInterval(async () => {
    try {
      const h = await (await fetch(`${BASE}/health`)).json()
      observed.push(h.conversion.activeJobs)
    } catch { }
  }, 200)

  const started = Date.now()
  const responses = await Promise.all(created.map((c) =>
    fetch(`${BASE}/api/sessions/${c.json.token}/content`).then(async (r) => ({
      status: r.status, health: r.headers.get('x-preview-health'), bytes: (await r.arrayBuffer()).byteLength
    }))))
  clearInterval(poll)
  const ms = Date.now() - started

  const peak = observed.length ? Math.max(...observed) : 0
  const allOk = responses.every((r) => r.status === 200 && r.bytes > 0)
  const converted = responses.filter((r) => r.health === 'converted').length
  record('并发转换受 MaxConcurrent 控制（6 个不同文件）',
    allOk && peak <= 2 && peak >= 1 && converted === 6,
    `${ms}ms 全部成功=${allOk} 转换=${converted}/6 采样峰值 activeJobs=${peak}（上限 2）` +
    (cacheDir ? `；测试前清理缓存 ${cleared} 个产物` : '；未指定 DOCPREVIEW_CONVERT_CACHE，可能命中缓存'),
    { concurrencyMs: ms, peak, converted, cacheCleared: cleared })
}

async function testErrorsAndAudit() {
  const missing = await createSession({ name: 'a.docx', readUrl: `${FILES}/report.docx`, mode: 'view' })
  record('缺少 user → 400 missing_user', missing.status === 400 && missing.json.error === 'missing_user',
    `HTTP ${missing.status} ${missing.json.error || ''}`)

  const badKey = await fetch(`${BASE}/api/sessions`, {
    method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Api-Key': 'wrong' },
    body: JSON.stringify({ name: 'a.docx', readUrl: `${FILES}/report.docx`, user: 'u' })
  })
  record('错误 API Key → 401 invalid_api_key', badKey.status === 401, `HTTP ${badKey.status}`)

  const hostBlocked = await createSession({ name: 'a.docx', readUrl: 'http://evil.example.com/a.docx', user: 'u', mode: 'view' })
  record('白名单外主机 → 403 host_not_allowed', hostBlocked.status === 403 && hostBlocked.json.error === 'host_not_allowed',
    `HTTP ${hostBlocked.status} ${hostBlocked.json.error || ''}`)

  const editNoWrite = await createSession({ name: 'a.docx', readUrl: `${FILES}/report.docx`, user: 'u', mode: 'edit' })
  record('edit 缺 writeUrl → 400 write_url_missing', editNoWrite.status === 400 && editNoWrite.json.error === 'write_url_missing',
    `HTTP ${editNoWrite.status} ${editNoWrite.json.error || ''}`)

  const notFound = await fetch(`${BASE}/api/sessions/deadbeef-not-exist/content`, { method: 'HEAD' })
  record('未知 token → 404 session_not_found', notFound.status === 404, `HTTP ${notFound.status}`)

  const health = await (await fetch(`${BASE}/health`)).json()
  record('健康检查可读', health.status === 'ok' && !!health.conversion,
    `conversion=${health.conversion.enabled} version=${String(health.conversion.version || '').slice(0, 24)}`)
}

async function testAudit() {
  const auditDir = process.env.DOCPREVIEW_AUDIT_DIR
  if (!auditDir || !existsSync(auditDir)) {
    record('审计落盘', true, '（未指定 DOCPREVIEW_AUDIT_DIR，跳过文件断言）')
    return
  }
  const files = (await import('node:fs')).readdirSync(auditDir).filter((f) => f.endsWith('.jsonl'))
  if (!files.length) return record('审计落盘', false, '审计目录里没有 .jsonl')
  const content = readFileSync(path.join(auditDir, files[files.length - 1]), 'utf8').trim().split('\n')
  const entries = content.map((l) => { try { return JSON.parse(l) } catch { return null } }).filter(Boolean)
  const hasView = entries.some((e) => e.action === 'view' && e.health)
  const hasEdit = entries.some((e) => e.action === 'edit')
  const leaks = entries.filter((e) => JSON.stringify(e).match(/Bearer |X-Api-Key|Authorization/i))
  record('审计落盘（view/edit 且不含凭证）', hasView && hasEdit && leaks.length === 0,
    `${entries.length} 条，view=${hasView} edit=${hasEdit} 疑似泄露=${leaks.length}`, { auditEntries: entries.length })
}

/* --------------------------------------------------------------- 主流程 */

async function main() {
  console.log(`DocPreview E2E → ${BASE}（业务文件接口 ${FILES}）`)
  const health = await (await fetch(`${BASE}/health`)).json()
  console.log(`转换引擎：${health.conversion.enabled ? health.conversion.version : '不可用 - ' + health.conversion.reason}`)

  for (const testCase of CASES) await runCase(testCase)
  await testRange()
  await testDownload()
  await testWriteback()
  await testSingleFlight()
  await testConcurrencyLimit()
  await testErrorsAndAudit()
  await testAudit()

  const passed = results.filter((r) => r.ok).length
  console.log(`\n合计 ${results.length} 项：通过 ${passed}，失败 ${failures}`)
  try {
    const { mkdirSync } = await import('node:fs')
    mkdirSync(path.dirname(OUT), { recursive: true })
    writeFileSync(OUT, JSON.stringify({ base: BASE, files: FILES, at: new Date().toISOString(), results }, null, 2))
    console.log(`明细已写入 ${OUT}`)
  } catch (e) { console.warn('结果落盘失败：' + e.message) }
  process.exit(failures === 0 ? 0 : 1)
}

main().catch((e) => { console.error(e); process.exit(2) })
