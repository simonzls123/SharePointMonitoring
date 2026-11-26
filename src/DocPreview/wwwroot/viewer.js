/**
 * DocPreview Viewer（只读）。
 *
 * 流程：HEAD 拿服务端体检/转换结论（Health）→ 按 Viewer 类型渲染：
 *   docx/xlsx/pptx → @silurus/ooxml（WASM + Canvas 滚动查看）
 *   pdf            → 浏览器原生（走 Range，大文件秒开）
 *   image / text   → 原生
 *   其它 / 不可读  → 下载卡片
 */
import { DocxScrollViewer } from './vendor/ooxml/docx.mjs'
import { PptxScrollViewer } from './vendor/ooxml/pptx.mjs'
import { XlsxViewer } from './vendor/ooxml/xlsx.mjs'

const $ = (id) => document.getElementById(id)
const boot = readBootstrap()
const downloadUrl = () =>
  (boot && boot.downloadUrl) || ((boot && boot.contentUrl) ? boot.contentUrl + '?dl=1' : '#')
const metrics = {
  scriptStartedAt: performance.now(),
  readyAt: null,
  interactiveAt: null,
  longTaskCount: 0,
  maxLongTaskMs: 0
}
window.__docPreviewMetrics = metrics
if (typeof PerformanceObserver === 'function') {
  try {
    new PerformanceObserver((list) => {
      for (const entry of list.getEntries()) {
        metrics.longTaskCount += 1
        metrics.maxLongTaskMs = Math.max(metrics.maxLongTaskMs, entry.duration)
      }
    }).observe({ type: 'longtask', buffered: true })
  } catch (e) {
    // The metric is optional in browsers without Long Tasks support.
  }
}

let viewer = null
let kind = ''
let pageTotal = 0
let matches = []
let matchIndex = 0

init()

/* ------------------------------------------------------------------ 启动 */
async function init() {
  const started = performance.now()
  const timer = setInterval(() => {
    $('ovElapsed').textContent = ((performance.now() - started) / 1000).toFixed(1) + ' s'
  }, 100)

  if (!boot || !boot.contentUrl) return fail('页面参数缺失', '无法确定要预览的文档。')

  $('fileName').textContent = boot.name || '未命名文档'
  $('fileName').title = boot.name || ''
  document.title = (boot.name || '文档') + ' · DocPreview'
  wireToolbar()

  let head
  try {
    head = await fetch(boot.contentUrl, { method: 'HEAD' })
  } catch (e) {
    clearInterval(timer)
    return fail('无法连接服务', String((e && e.message) || e))
  }

  if (!head.ok) {
    const info = await readError(head)
    clearInterval(timer)
    showBadges({ health: 'unreadable' })
    return fail(head.status === 404 ? '会话不存在或已过期' : '无法打开文档',
      info.message || ('服务返回 ' + head.status))
  }

  const health = head.headers.get('X-Preview-Health') || 'ok'
  const note = decodeHeader(head.headers.get('X-Preview-Note'))
  const serverName = decodeHeader(head.headers.get('X-Preview-Name'))
  kind = head.headers.get('X-Preview-Viewer') || 'download'
  if (serverName) {
    $('fileName').textContent = serverName
    $('fileName').title = serverName
  }
  showBadges({ health, kind })
  if (note) showBanner(note, health)

  try {
    switch (kind) {
      case 'docx': await renderDocx(); break
      case 'pptx': await renderPptx(); break
      case 'xlsx': await renderXlsx(); break
      case 'pdf': renderPdf(); break
      case 'image': renderImage(); break
      case 'text': await renderText(); break
      default: renderDownload(health, note)
    }
  } catch (e) {
    console.warn(e)
    renderPreviewFallback(health, note, e)
  } finally {
    clearInterval(timer)
    hideOverlay()
  }
}

/* ------------------------------------------------------------------ 渲染器 */
async function renderDocx() {
  await probeContentSize()
  viewer = new DocxScrollViewer($('host'), {
    mode: 'worker',
    gap: 26,
    background: '#f5f6f8',
    pageShadow: '0 2px 10px rgba(0,0,0,.18)',
    enableTextSelection: true,
    progressiveLayout: true,
    sliceLayout: true,
    onLayoutProgress: ({ committedUnits }) => {
      $('ovText').textContent = `正在后台排版，已提交 ${committedUnits} 个内容单元…`
    },
    onLayoutPartial: ({ availableUnits }) => {
      $('ovText').textContent = `已生成 ${availableUnits} 页，首屏仍在准备…`
    },
    onScaleChange: (s) => { $('zoomPct').textContent = Math.round(s * 100) + '%' },
    onVisiblePageChange: (top, total) => {
      pageTotal = total || pageTotal
      $('pageInfo').textContent = (top + 1) + ' / ' + (pageTotal || '?')
    },
    onError: (e) => showToast('渲染提示：' + ((e && e.message) || e), true)
  })
  await viewer.load(boot.contentUrl)
  $('navGroup').style.display = ''
  $('findBtn').style.display = ''
  $('pageInfo').textContent = '1 / ' + (viewer.pageCount || '?')
}

async function renderPptx() {
  await probeContentSize()
  viewer = new PptxScrollViewer($('host'), {
    mode: 'worker',
    gap: 26,
    background: '#f5f6f8',
    pageShadow: '0 2px 10px rgba(0,0,0,.18)',
    progressiveLayout: true,
    sliceLayout: true,
    onLayoutProgress: ({ committedUnits }) => {
      $('ovText').textContent = `正在后台排版，已提交 ${committedUnits} 个内容单元…`
    },
    onLayoutPartial: ({ availableUnits }) => {
      $('ovText').textContent = `已生成 ${availableUnits} 页，首屏仍在准备…`
    },
    onScaleChange: (s) => { $('zoomPct').textContent = Math.round(s * 100) + '%' },
    onVisibleSlideChange: (top, total) => {
      pageTotal = total || pageTotal
      $('pageInfo').textContent = (top + 1) + ' / ' + (pageTotal || '?')
    },
    onError: (e) => showToast('渲染提示：' + ((e && e.message) || e), true)
  })
  await viewer.load(boot.contentUrl)
  $('navGroup').style.display = ''
  $('findBtn').style.display = ''
  $('pageInfo').textContent = '1 / ' + (viewer.slideCount || '?')
}

async function renderXlsx() {
  await probeContentSize()
  viewer = new XlsxViewer($('host'), {
    showZoomSlider: true,
    onScaleChange: (s) => { $('zoomPct').textContent = Math.round(s * 100) + '%' }
  })
  await viewer.load(boot.contentUrl)
  if (viewer.relayout) await viewer.relayout()
  $('findBtn').style.display = ''
  $('navGroup').style.display = 'none'
}

function renderPdf() {
  $('navGroup').style.display = 'none'
  $('zoomGroup').style.display = 'none'
  const frame = document.createElement('iframe')
  frame.className = 'dp-frame'
  frame.src = boot.contentUrl
  frame.title = boot.name
  $('host').appendChild(frame)
}

function renderImage() {
  $('navGroup').style.display = 'none'
  $('zoomGroup').style.display = 'none'
  const wrap = document.createElement('div')
  wrap.className = 'dp-image-wrap'
  const img = document.createElement('img')
  img.src = boot.contentUrl
  img.alt = boot.name
  wrap.appendChild(img)
  $('host').replaceWith(Object.assign(wrap, { id: 'host' }))
}

async function renderText() {
  $('navGroup').style.display = 'none'
  $('zoomGroup').style.display = 'none'
  const response = await fetch(boot.contentUrl)
  const text = await response.text()
  const limit = 4 * 1024 * 1024
  const pre = document.createElement('pre')
  pre.className = 'dp-text'
  pre.textContent = text.length > limit
    ? text.slice(0, limit) + '\n\n…（内容过长，已截断显示，完整内容请下载）'
    : text
  $('host').classList.add('plain')
  $('host').appendChild(pre)
  $('findBtn').style.display = ''
}

function renderDownload(health, note) {
  $('navGroup').style.display = 'none'
  $('zoomGroup').style.display = 'none'
  $('findBtn').style.display = 'none'
  const box = document.createElement('div')
  box.className = 'dp-center-card'
  box.innerHTML =
    '<div class="dp-card">' +
    '<div class="dp-icon">📄</div>' +
    '<h2>' + (health === 'unreadable' ? '该文件无法在线预览' : '该格式不支持在线预览') + '</h2>' +
    '<p>' + escapeHtml(note || '请下载后用本地应用打开。') + '</p>' +
    '<div class="dp-actions"><a class="dp-btn primary" href="' + escapeHtml(downloadUrl()) + '" download>下载文件</a></div>' +
    '<div class="dp-meta">文件名：' + escapeHtml(boot.name || '') + '</div>' +
    '</div>'
  $('host').appendChild(box)
  hideOverlay()
}

function renderPreviewFallback(health, note, error) {
  try {
    if (viewer && viewer.destroy) viewer.destroy()
  } catch (e) {}
  viewer = null
  $('host').replaceChildren()
  $('navGroup').style.display = 'none'
  $('zoomGroup').style.display = 'none'
  $('findBtn').style.display = 'none'
  const reason = (error && error.message) || String(error || '未知错误')
  const officeUrl = boot && boot.token
    ? `/s/${encodeURIComponent(boot.token)}`
    : ''
  const officeAction = officeUrl
    ? '<a class="dp-btn primary" href="' + escapeHtml(officeUrl) + '">使用 Office 兼容查看</a>'
    : ''
  const downloadAction =
    '<a class="dp-btn" href="' + escapeHtml(downloadUrl()) + '" download>下载文件</a>'
  const box = document.createElement('div')
  box.className = 'dp-center-card'
  box.innerHTML =
    '<div class="dp-card">' +
    '<div class="dp-icon">📄</div>' +
    '<h2>文件超出快速预览范围</h2>' +
    '<p>快速 Canvas 渲染未完成。可以选择 Office 兼容查看继续打开，或下载原文件。</p>' +
    '<div class="dp-actions">' + officeAction + downloadAction + '</div>' +
    '<div class="dp-meta">' +
    escapeHtml((note ? note + '；' : '') + '原因：' + reason.slice(0, 300)) +
    '</div>' +
    '</div>'
  $('host').appendChild(box)
  hideOverlay()
}

/* ------------------------------------------------------------------ 工具栏 */
function wireToolbar() {
  $('zoomIn').onclick = () => safe(() => viewer.zoomIn())
  $('zoomOut').onclick = () => safe(() => viewer.zoomOut())
  $('fitWidth').onclick = () => safe(() => viewer.fitWidth())
  $('fitPage').onclick = () => safe(() => viewer.fitPage())
  $('fullBtn').onclick = toggleFullscreen
  $('dlBtn').onclick = () => { location.href = downloadUrl() }
  if (boot && boot.token) {
    const btn = $('editBtn')
    btn.style.display = ''
    if (boot.canEdit && boot.editorUrl) {
      btn.title = '编辑文档'
      btn.onclick = () => { location.href = boot.editorUrl }
    } else {
      btn.title = '使用 DMS Office 查看'
      btn.textContent = 'DMS Office 查看'
      btn.onclick = () => { location.href = `/s/${encodeURIComponent(boot.token)}` }
    }
  }
  $('prevBtn').onclick = () => go(-1)
  $('nextBtn').onclick = () => go(1)
  wireFind()
  window.addEventListener('keydown', onKey)
  window.addEventListener('beforeunload', () => { try { if (viewer) viewer.destroy() } catch (e) { } })
}

function go(delta) {
  if (!viewer) return
  const total = kind === 'pptx' ? viewer.slideCount : viewer.pageCount
  const top = kind === 'pptx' ? viewer.topVisibleSlide : viewer.topVisiblePage
  const next = Math.min(Math.max((top || 0) + delta, 0), Math.max((total || 1) - 1, 0))
  if (kind === 'pptx') viewer.scrollToSlide && viewer.scrollToSlide(next, { behavior: 'smooth' })
  else viewer.scrollToPage && viewer.scrollToPage(next, { behavior: 'smooth' })
}

function onKey(e) {
  const tag = (e.target && e.target.tagName) || ''
  const editable = tag === 'INPUT' || tag === 'TEXTAREA'
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') { e.preventDefault(); openFind(); return }
  if (e.key === 'Escape') { closeFind(); return }
  if (editable) return
  if ((e.ctrlKey || e.metaKey) && (e.key === '=' || e.key === '+')) { e.preventDefault(); safe(() => viewer.zoomIn()) }
  else if ((e.ctrlKey || e.metaKey) && e.key === '-') { e.preventDefault(); safe(() => viewer.zoomOut()) }
  else if (e.key === 'PageDown') { e.preventDefault(); go(1) }
  else if (e.key === 'PageUp') { e.preventDefault(); go(-1) }
}

function toggleFullscreen() {
  if (document.fullscreenElement) document.exitFullscreen()
  else if (document.documentElement.requestFullscreen) document.documentElement.requestFullscreen()
}

/* ------------------------------------------------------------------ 查找 */
function wireFind() {
  $('findBtn').onclick = openFind
  $('findClose').onclick = closeFind
  $('findNext').onclick = () => findStep(1)
  $('findPrev').onclick = () => findStep(-1)
  $('findInput').addEventListener('keydown', (e) => {
    if (e.key === 'Enter') { e.preventDefault(); findStep(e.shiftKey ? -1 : 1) }
  })
  let debounce = null
  $('findInput').addEventListener('input', () => {
    clearTimeout(debounce)
    debounce = setTimeout(runFind, 260)
  })
}

function openFind() {
  if (!viewer || !viewer.findText) return
  $('findBar').classList.add('show')
  $('findInput').focus()
  $('findInput').select()
}

function closeFind() {
  $('findBar').classList.remove('show')
  matches = []
  $('findHits').textContent = ''
  try { if (viewer && viewer.clearFind) viewer.clearFind() } catch (e) { }
}

async function runFind() {
  const q = $('findInput').value
  if (!viewer || !viewer.findText || !q) return
  try {
    matches = (await viewer.findText(q)) || []
    matchIndex = matches.length ? 0 : -1
    $('findHits').textContent = matches.length ? '1 / ' + matches.length : '无结果'
  } catch (e) {
    matches = []
    $('findHits').textContent = '查找失败'
  }
}

async function findStep(delta) {
  if (!viewer) return
  if (!matches.length) { await runFind(); if (!matches.length) return }
  try {
    if (delta > 0) await viewer.findNext()
    else await viewer.findPrev()
    matchIndex = (matchIndex + delta + matches.length) % matches.length
    $('findHits').textContent = (matchIndex + 1) + ' / ' + matches.length
  } catch (e) { }
}

/* ------------------------------------------------------------------ 取流 */
/**
 * 取流由查看器内部完成（官方推荐用法 viewer.load(url)）。
 * 这里只先探一次大小，把"下载中"状态显示得具体一点。
 */
async function probeContentSize() {
  try {
    const response = await fetch(boot.contentUrl, { headers: { Range: 'bytes=0-0' } })
    const range = response.headers.get('content-range') || ''
    const total = Number(range.split('/')[1] || response.headers.get('content-length') || 0)
    if (total > 0) {
      $('ovTitle').textContent = '正在读取文档…'
      $('ovText').textContent = `文档大小 ${(total / 1048576).toFixed(2)} MB，正在解析渲染…`
    }
  } catch (e) { /* 探测失败不影响正常加载 */ }
}

async function fetchWithProgress(url) {
  const response = await fetch(url)
  if (!response.ok) {
    const info = await readError(response)
    throw new Error(info.message || ('服务返回 ' + response.status))
  }
  const total = Number(response.headers.get('content-length') || 0)
  $('ovTitle').textContent = '正在下载文档…'
  if (!response.body) return await response.arrayBuffer()

  const reader = response.body.getReader()
  const chunks = []
  let received = 0
  for (; ;) {
    const step = await reader.read()
    if (step.done) break
    chunks.push(step.value)
    received += step.value.length
    if (total) {
      $('ovBar').style.width = Math.min(100, received / total * 100).toFixed(1) + '%'
      $('ovText').textContent = '已接收 ' + (received / 1048576).toFixed(1) + ' / ' + (total / 1048576).toFixed(1) + ' MB'
    }
  }
  const out = new Uint8Array(received)
  let offset = 0
  for (const chunk of chunks) { out.set(chunk, offset); offset += chunk.length }
  return out.buffer
}

async function readError(response) {
  try {
    const type = response.headers.get('content-type') || ''
    if (type.includes('json')) return await response.json()
    return { message: await response.text() }
  } catch (e) { return {} }
}

/* ------------------------------------------------------------------ UI 工具 */
function showBadges(info) {
  const healthLabels = { ok: '正常', converted: '已转换', repaired: '修复预览', salvaged: '抢救预览', unreadable: '不可读' }
  const typeLabels = { docx: 'Word', xlsx: 'Excel', pptx: 'PPT', pdf: 'PDF', image: '图片', text: '文本', download: '下载' }
  const ext = (boot.ext || '').replace('.', '').toUpperCase()
  const parts = []
  if (ext) parts.push('<span class="dp-pill">' + escapeHtml(ext) + '</span>')
  if (info.kind && typeLabels[info.kind]) parts.push('<span class="dp-pill">' + typeLabels[info.kind] + '</span>')
  if (info.health && healthLabels[info.health]) parts.push('<span class="dp-pill ' + info.health + '">' + healthLabels[info.health] + '</span>')
  $('badges').innerHTML = parts.join(' ')
}

function showBanner(note, health) {
  const host = $('bannerHost')
  host.innerHTML = '<div class="dp-banner ' + health + '"><span>' + escapeHtml(note) +
    '</span><button class="close" title="关闭">✕</button></div>'
  host.querySelector('.close').onclick = () => { host.innerHTML = '' }
}

function hideOverlay() {
  const overlay = $('overlay')
  if (!overlay) return
  metrics.readyAt = performance.now()
  requestAnimationFrame(() => {
    requestAnimationFrame(() => {
      metrics.interactiveAt = performance.now()
    })
  })
  overlay.classList.add('hidden')
  setTimeout(() => { if (overlay.parentNode) overlay.remove() }, 260)
}

function fail(title, message) {
  const download = (boot && boot.contentUrl)
    ? '<div class="dp-actions"><a class="dp-btn ghost" href="' + escapeHtml(downloadUrl()) + '" download>尝试下载</a></div>'
    : ''
  $('host').innerHTML =
    '<div class="dp-center-card"><div class="dp-card">' +
    '<div class="dp-icon">⚠️</div>' +
    '<h2>' + escapeHtml(title) + '</h2>' +
    '<p>' + escapeHtml(message || '') + '</p>' + download +
    '</div></div>'
  hideOverlay()
}

let toastTimer = null
function showToast(text, isError) {
  const el = $('toast')
  el.textContent = text
  el.className = 'dp-toast show' + (isError ? ' error' : '')
  clearTimeout(toastTimer)
  toastTimer = setTimeout(() => { el.className = 'dp-toast' + (isError ? ' error' : '') }, 3600)
}

function safe(fn) {
  try { fn() } catch (e) { console.warn(e) }
}

function decodeHeader(value) {
  if (!value) return ''
  try { return decodeURIComponent(value) } catch (e) { return value }
}

function readBootstrap() {
  const el = document.getElementById('docpreview-bootstrap')
  if (!el) return null
  try { return JSON.parse(el.textContent || '{}') } catch (e) { return null }
}

function escapeHtml(value) {
  return String(value == null ? '' : value)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;')
}
