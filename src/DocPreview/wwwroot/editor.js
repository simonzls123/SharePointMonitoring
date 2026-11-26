/**
 * DocPreview Editor（单用户基础编辑 + 直接写回）。
 *
 * 编辑器：@casualoffice/docs 官方 embed 运行时（MIT），以 iframe 方式挂载。
 * 桥接协议（官方 embed 的 postMessage 协议，消息体 {type, app:'docs', v:1, data, id?}）：
 *   embed → host : casual.hello / casual.ready / casual.load.request / casual.save.request / casual.error
 *   host  → embed: casual.hello（握手）/ casual.command.set.viewmode 等
 * 加载：host 回 {ok:true, bytes, fileName}；保存：host 回 {ok:true, etag?}
 * 写回：PUT {contentUrl} → DocPreview 原样转发业务 writeUrl（PRD §9，不审批）
 */
const $ = (id) => document.getElementById(id)
const boot = readBootstrap()
const APP = 'docs'
const V = 1

let frame = null
let bytesCache = null
let saveCount = 0
let loadTimer = null
let editorError = ''
let pageObserver = null
let pageObserverElements = []
let frameSkinQueued = false
let dirty = false

init()

function init() {
  const started = performance.now()
  loadTimer = setInterval(() => {
    $('ovElapsed').textContent = ((performance.now() - started) / 1000).toFixed(1) + ' s'
  }, 100)

  if (!boot || !boot.contentUrl || !boot.canEdit) {
    clearInterval(loadTimer)
    hardFail('该会话不支持编辑', '请由业务系统用 mode=edit 创建会话，并提供 writeUrl。')
    return
  }

  $('fileName').textContent = boot.name || '未命名文档'
  $('fileName').title = boot.name || ''
  document.title = '编辑 · ' + (boot.name || '文档')
  showBadges()

  $('backBtn').onclick = () => { location.href = boot.viewerUrl }
  $('dlBtn').onclick = () => { location.href = boot.contentUrl + '?dl=1' }
  $('pagePanelToggle').onclick = togglePagePanel
  applyInitialLayout()
  guardSaveBufferTransfer()
  $('saveNow').onclick = () => {
    // 官方 embed 目前没有暴露"命令式触发保存"，这里给出准确提示而不是假装保存
    showToast('请在编辑器工具栏点击保存（Ctrl+S），改动会自动写回业务系统')
  }

  // 编辑器只支持 docx；其它格式给明确提示 + 下载
  if ((boot.ext || '').toLowerCase() !== '.docx') {
    clearInterval(loadTimer)
    hideOverlay()
    hardFail('该格式暂不支持在线编辑', '当前编辑能力覆盖 Word（.docx）。其它格式请下载后用本地应用编辑。')
    return
  }

  frame = $('editorFrame')
  frame.src = 'vendor/casual/embed/embed.html?app=' + APP + '&docId=' + encodeURIComponent(boot.token) + '&viewMode=editor'
  frame.addEventListener('load', installOfficeSkin)
  window.addEventListener('message', onMessage)
  window.addEventListener('beforeunload', (e) => {
    if (!dirty) return
    e.preventDefault()
    e.returnValue = ''
  })
}

/* ------------------------------------------------------------------ 协议桥 */
async function onMessage(event) {
  if (event.origin !== location.origin) return
  const msg = event.data
  if (!msg || typeof msg.type !== 'string' || !msg.type.startsWith('casual.')) return
  if (msg.app !== APP || msg.v !== V) return

  switch (msg.type) {
    case 'casual.hello':
      reply({ type: 'casual.hello', data: { capabilities: ['load', 'save', 'selection'] } })
      return
    case 'casual.ready':
      clearInterval(loadTimer)
      installOfficeSkin()
      setSaveState('saved', '已就绪')
      return
    case 'casual.load.request':
      return handleLoad(msg)
    case 'casual.save.request':
      return handleSave(msg)
    case 'casual.error':
      setSaveState('error', '编辑器报错')
      editorError = (msg.data && msg.data.message) || '未知错误'
      // 把编辑器错误挂到 DOM 上：自动化测试和用户反馈都能直接取证
      document.documentElement.dataset.editorError = editorError
      showToast('编辑器：' + editorError, true)
      return
    default:
      return
  }
}

async function handleLoad(msg) {
  try {
    const response = await fetch(boot.contentUrl)
    if (!response.ok) {
      const info = await safeJson(response)
      throw new Error(info.message || ('服务返回 ' + response.status))
    }
    const buffer = await response.arrayBuffer()
    bytesCache = buffer
    $('ovTitle').textContent = '正在渲染文档…'
    $('ovBar').style.width = '100%'
    reply({
      type: 'casual.load.request',
      id: msg.id,
      data: { ok: true, bytes: buffer, fileName: boot.name }
    })
  } catch (e) {
    reply({
      type: 'casual.load.request',
      id: msg.id,
      data: { ok: false, code: 'load_failed', message: String((e && e.message) || e) }
    })
    setSaveState('error', '载入失败')
  }
}

async function handleSave(msg) {
  const bytes = (msg.data && msg.data.bytes) || bytesCache
  if (!bytes) {
    reply({ type: 'casual.save.request', id: msg.id, data: { ok: false, code: 'no_content', message: '没有可保存的内容' } })
    return
  }
  setSaveState('saving', '正在写回…')
  try {
    const response = await fetch(boot.contentUrl, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/vnd.openxmlformats-officedocument.wordprocessingml.document' },
      body: bytes
    })
    const info = await safeJson(response)
    if (!response.ok) throw new Error((info && info.message) || ('服务返回 ' + response.status))
    saveCount++
    dirty = false
    setSaveState('saved', '已写回业务系统 ' + new Date().toLocaleTimeString('zh-CN', { hour12: false }))
    showToast('已保存并写回业务系统')
    reply({ type: 'casual.save.request', id: msg.id, data: { ok: true, etag: info && info.sha256 } })
  } catch (e) {
    dirty = true
    setSaveState('error', '写回失败')
    showToast('写回失败：' + ((e && e.message) || e), true)
    reply({
      type: 'casual.save.request',
      id: msg.id,
      data: { ok: false, code: 'write_failed', message: String((e && e.message) || e) }
    })
  }
}

function reply({ type, data, id }) {
  if (!frame || !frame.contentWindow) return
  const message = { type, app: APP, v: V, data }
  if (id) message.id = id
  frame.contentWindow.postMessage(message, location.origin)
}

/* ------------------------------------------------------------------ UI 工具 */
function setSaveState(state, text) {
  $('saveDot').className = 'dp-dot ' + state
  $('saveText').textContent = text
}

function showBadges() {
  const ext = (boot.ext || '').replace('.', '').toUpperCase()
  const parts = []
  if (ext) parts.push('<span class="dp-pill">' + esc(ext) + '</span>')
  parts.push('<span class="dp-pill">可编辑</span>')
  $('badges').innerHTML = parts.join(' ')
}

function hideOverlay() {
  const overlay = $('overlay')
  if (!overlay) return
  overlay.classList.add('hidden')
  setTimeout(() => { if (overlay.parentNode) overlay.remove() }, 260)
}

function applyInitialLayout() {
  if (window.matchMedia('(max-width: 900px)').matches) {
    document.querySelector('.dp-editor-body')?.classList.add('pages-closed')
    $('pagePanelToggle')?.setAttribute('aria-pressed', 'false')
  }
}

/**
 * Casual's embed transfers the save ArrayBuffer to the host and can then touch
 * the same buffer again. Structured cloning keeps the editor's copy alive; the
 * HTTP write-back already copies the bytes before responding.
 */
function guardSaveBufferTransfer() {
  if (window.__dpSaveTransferGuard) return
  const originalPostMessage = window.postMessage.bind(window)
  window.postMessage = function (message, targetOrigin, transfer) {
    if (message?.type === 'casual.save.request' && Array.isArray(transfer) && transfer.length) {
      return originalPostMessage(message, targetOrigin)
    }
    return originalPostMessage(message, targetOrigin, transfer)
  }
  window.__dpSaveTransferGuard = true
}

function togglePagePanel() {
  const body = document.querySelector('.dp-editor-body')
  if (!body) return
  const closed = body.classList.toggle('pages-closed')
  $('pagePanelToggle')?.setAttribute('aria-pressed', String(!closed))
}

/**
 * The embedding runtime owns editing, saving and layout. This layer only adds an
 * Office-style ribbon treatment and page navigation, keeping the fast MIT
 * editor underneath untouched.
 */
function installOfficeSkin() {
  if (!frame || frameSkinQueued) return
  frameSkinQueued = true
  requestAnimationFrame(() => {
    frameSkinQueued = false
    try {
      const doc = frame.contentDocument
      if (!doc || !doc.body) return
      injectFrameStyles(doc)
      decorateRibbon(doc)
      localizeEditorChrome(doc)
      renderPageNavigation(doc)
      waitForEditor(doc)
      hideOverlay()
    } catch (e) {
      // Cross-origin embeds can still use the outer Office shell.
    }
  })
}

function injectFrameStyles(doc) {
  if (doc.getElementById('dp-office-skin')) return
  const style = doc.createElement('style')
  style.id = 'dp-office-skin'
  style.textContent = FRAME_SKIN_CSS
  doc.head?.appendChild(style)
}

function decorateRibbon(doc) {
  const menuBar = doc.querySelector('[role="toolbar"][aria-label="Menu bar"]')
  if (menuBar) {
    const labels = {
      File: ['文件', 'file'],
      Edit: ['开始', 'start'],
      Insert: ['插入', 'insert'],
      Format: ['格式', 'format'],
      View: ['视图', 'view'],
      Tools: ['工具', 'tools'],
      Help: ['帮助', 'help']
    }
    menuBar.dataset.dpOfficeRibbon = 'menu'
    for (const button of menuBar.querySelectorAll('button')) {
      const original = button.dataset.dpOriginalLabel || (button.textContent || '').trim()
      const item = labels[original]
      if (!item) continue
      if (!button.dataset.dpOriginalLabel) button.dataset.dpOriginalLabel = original
      button.dataset.dpOfficeTab = item[1]
      if ((button.textContent || '').trim() !== item[0]) button.textContent = item[0]
    }
    if (!menuBar.dataset.dpWired) {
      menuBar.addEventListener('click', (event) => {
        const button = event.target?.closest?.('button')
        if (!button?.dataset.dpOfficeTab) return
        for (const tab of menuBar.querySelectorAll('button[data-dp-office-tab]')) {
          tab.toggleAttribute('data-dp-active', tab === button)
        }
      }, true)
      menuBar.dataset.dpWired = '1'
    }
    if (!menuBar.querySelector('[data-dp-active]')) {
      menuBar.querySelector('[data-dp-office-tab="start"]')?.setAttribute('data-dp-active', '')
    }
  }

  const formatBar = doc.querySelector('[role="toolbar"][aria-label="Formatting toolbar"]')
  if (formatBar) {
    formatBar.dataset.dpOfficeRibbon = 'format'
    const groupLabels = {
      History: '撤销',
      Zoom: '缩放',
      Styles: '样式',
      Font: '字体',
      'Text formatting': '文本',
      Script: '上下标',
      Alignment: '段落',
      'List formatting': '列表'
    }
    for (const group of Array.from(formatBar.children).filter(el => el.getAttribute('role') === 'group')) {
      const aria = group.getAttribute('aria-label') || ''
      const label = groupLabels[aria] || aria
      if (label && group.dataset.dpRibbonGroup !== label) group.dataset.dpRibbonGroup = label
    }
  }
}

function waitForEditor(doc) {
  const editor = doc.querySelector('.docx-editor, .ProseMirror, [contenteditable="true"]')
  if (editor && !doc.body.dataset.dpSkinReady) {
    doc.body.dataset.dpSkinReady = '1'
    hideOverlay()
  }
  if (!doc.body.dataset.dpSkinObserved) {
    const observer = new MutationObserver(() => installOfficeSkin())
    observer.observe(doc.body, { childList: true, subtree: true })
    doc.body.dataset.dpSkinObserved = '1'
  }
  if (!doc.body.dataset.dpDirtyWired) {
    doc.addEventListener('input', (event) => {
      const target = event.target
      if (!event.isTrusted || !event.inputType || !target?.closest?.('[contenteditable="true"]')) return
      dirty = true
      if (!editorError) setSaveState('saving', '有未保存更改，正在自动保存…')
    }, true)
    doc.body.dataset.dpDirtyWired = '1'
  }
}

function localizeEditorChrome(doc) {
  const statusBar = doc.querySelector('[role="status"][aria-label="Document status"]')
  if (statusBar) {
    statusBar.setAttribute('aria-label', '文档状态')
    for (const item of statusBar.children) {
      if (item.children.length) continue
      const text = (item.textContent || '').trim()
      let translated = text
        .replace(/^Page (\d+) of (\d+)$/, '第 $1 页，共 $2 页')
        .replace(/^(\d+) words$/, '$1 词')
        .replace(/^(\d+) characters$/, '$1 字符')
        .replace(/^~(\d+) min read$/, '约 $1 分钟阅读')
        .replace(/^Estimated (\d+) minutes? read$/, '约 $1 分钟阅读')
      if (translated !== text) {
        item.textContent = translated
        item.setAttribute('aria-label', translated)
      }
    }
  }

  const recovery = Array.from(doc.querySelectorAll('[role="status"]'))
    .find(el => (el.textContent || '').includes('Unsaved changes') || (el.textContent || '').includes('检测到未保存'))
  if (recovery) {
    recovery.dataset.dpRecovery = '1'
    translateTextNodes(recovery, [
      ['Unsaved changes', '检测到未保存的更改'],
      ['from', '来自'],
      ['Untitled', '未命名文档'],
      ['(moments ago)', '（刚刚）'],
      [/(\d+) min ago/, '$1 分钟前'],
      [/(\d+) mins ago/, '$1 分钟前'],
      [/(\d+) minutes ago/, '$1 分钟前'],
      [/(\d+) hour ago/, '$1 小时前'],
      [/(\d+) hours ago/, '$1 小时前'],
      ['— restore them?', '，是否恢复？']
    ])
    for (const button of recovery.querySelectorAll('button')) {
      const text = (button.textContent || '').trim()
      if (text === 'Restore') button.textContent = '恢复'
      else if (text === 'Discard') button.textContent = '放弃'
    }
  }
}

function translateTextNodes(root, replacements) {
  const walker = root.ownerDocument.createTreeWalker(root, 4)
  let node = walker.nextNode()
  while (node) {
    let text = node.nodeValue || ''
    for (const [search, replacement] of replacements) {
      text = typeof search === 'string'
        ? text.replace(search, replacement)
        : text.replace(search, replacement)
    }
    if (text !== node.nodeValue) node.nodeValue = text
    node = walker.nextNode()
  }
}

function renderPageNavigation(doc) {
  const pages = Array.from(doc.querySelectorAll('.layout-page[data-page-number]'))
  if (!pages.length) return
  $('pageCount').textContent = String(pages.length)

  if (pageObserverElements.length !== pages.length || pageObserverElements.some((page, i) => page !== pages[i])) {
    pageObserver?.disconnect()
    pageObserverElements = pages
    const list = $('pageList')
    list.innerHTML = ''
    pages.forEach((page, index) => {
      const number = page.getAttribute('data-page-number') || String(index + 1)
      const button = document.createElement('button')
      button.type = 'button'
      button.className = 'dp-page-thumb'
      button.setAttribute('aria-label', '第 ' + number + ' 页')
      button.innerHTML = '<span class="dp-page-sheet" aria-hidden="true"></span><span class="dp-page-no">' + esc(number) + '</span>'
      button.addEventListener('click', () => {
        page.scrollIntoView({ behavior: 'smooth', block: 'start' })
        setActivePage(index)
      })
      list.appendChild(button)
    })
    setActivePage(0)

    try {
      pageObserver = new IntersectionObserver((entries) => {
        const visible = entries
          .filter(entry => entry.isIntersecting)
          .sort((a, b) => Math.abs(a.boundingClientRect.top) - Math.abs(b.boundingClientRect.top))[0]
        if (!visible) return
        const index = pages.indexOf(visible.target)
        if (index >= 0) setActivePage(index)
      }, { root: null, threshold: [0.15, 0.45, 0.75] })
      pages.forEach(page => pageObserver.observe(page))
    } catch (e) {
      // Page navigation stays clickable if IntersectionObserver is unavailable.
    }
  }
}

function setActivePage(index) {
  const buttons = document.querySelectorAll('.dp-page-thumb')
  buttons.forEach((button, i) => {
    if (i === index) button.setAttribute('aria-current', 'page')
    else button.removeAttribute('aria-current')
  })
}

function hardFail(title, message) {
  const body = document.querySelector('.dp-editor-body')
  if (body) {
    body.innerHTML = '<div class="dp-center-card"><div class="dp-card">' +
      '<div class="dp-icon">⚠️</div><h2>' + esc(title) + '</h2><p>' + esc(message) + '</p>' +
      '<div class="dp-actions"><a class="dp-btn ghost" href="' + (boot ? boot.contentUrl + '?dl=1' : '#') + '" download>下载文件</a>' +
      '<a class="dp-btn primary" href="' + (boot ? boot.viewerUrl : '#') + '">返回预览</a></div></div></div>'
  }
  setSaveState('error', '不可编辑')
}

let toastTimer = null
function showToast(text, isError) {
  const el = $('toast')
  el.textContent = text
  el.className = 'dp-toast show' + (isError ? ' error' : '')
  clearTimeout(toastTimer)
  toastTimer = setTimeout(() => { el.className = 'dp-toast' + (isError ? ' error' : '') }, 3600)
}

async function safeJson(response) {
  try { return await response.json() } catch (e) { return null }
}

function readBootstrap() {
  const el = document.getElementById('docpreview-bootstrap')
  if (!el) return null
  try { return JSON.parse(el.textContent || '{}') } catch (e) { return null }
}

function esc(value) {
  return String(value == null ? '' : value)
    .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;').replace(/'/g, '&#39;')
}

const FRAME_SKIN_CSS = `
  :root {
    --doc-chrome: #ffffff !important;
    --doc-bg-subtle: #ffffff !important;
    --doc-surface: #ffffff !important;
    --doc-border: #dfe2e6 !important;
    --doc-border-light: #e8eaed !important;
    --doc-text-on-surface: #2b3038 !important;
    --doc-text-muted: #6d747e !important;
    --doc-accent: #d64b20 !important;
  }
  html, body { background: #ffffff !important; }
  [role="toolbar"][aria-label="Menu bar"] {
    min-height: 35px !important;
    gap: 2px !important;
    padding: 1px 10px 0 !important;
    border-bottom: 1px solid #e6e8eb !important;
    background: #fff !important;
  }
  [role="toolbar"][aria-label="Menu bar"] button {
    position: relative !important;
    height: 32px !important;
    min-height: 32px !important;
    padding: 0 10px !important;
    border-radius: 4px 4px 0 0 !important;
    font-size: 11.5px !important;
    font-weight: 500 !important;
    color: #4d535c !important;
  }
  [role="toolbar"][aria-label="Menu bar"] button:hover {
    background: #f3f4f6 !important;
  }
  [role="toolbar"][aria-label="Menu bar"] button[data-dp-active] {
    color: #bd421a !important;
    font-weight: 700 !important;
    background: #fff5f1 !important;
  }
  [role="toolbar"][aria-label="Menu bar"] button[data-dp-active]::after {
    content: "";
    position: absolute;
    left: 8px;
    right: 8px;
    bottom: 0;
    height: 2px;
    border-radius: 2px 2px 0 0;
    background: #d64b20;
  }
  [role="toolbar"][aria-label="Formatting toolbar"] {
    height: 66px !important;
    min-height: 66px !important;
    margin: 0 !important;
    padding: 0 9px !important;
    border-radius: 0 !important;
    border-bottom: 1px solid #d9dde2 !important;
    background: #fff !important;
    gap: 0 !important;
    overflow-x: auto !important;
    overflow-y: hidden !important;
    box-shadow: 0 1px 2px rgba(15, 23, 42, .04) !important;
    scrollbar-width: thin !important;
    scrollbar-color: #d3d8df transparent !important;
  }
  [role="toolbar"][aria-label="Formatting toolbar"]::-webkit-scrollbar {
    height: 6px !important;
  }
  [role="toolbar"][aria-label="Formatting toolbar"]::-webkit-scrollbar-thumb {
    background: #ced4dc !important;
    border: 1px solid #fff !important;
    border-radius: 6px !important;
  }
  [role="toolbar"][aria-label="Formatting toolbar"] > [role="group"] {
    position: relative !important;
    box-sizing: border-box !important;
    height: 65px !important;
    min-height: 65px !important;
    padding: 7px 8px 19px !important;
    border: 0 !important;
    border-right: 1px solid #e9ebee !important;
    border-radius: 0 !important;
    gap: 3px !important;
    flex: 0 0 auto !important;
  }
  [role="toolbar"][aria-label="Formatting toolbar"] > [role="group"]:last-of-type {
    border-right: 0 !important;
  }
  [role="toolbar"][aria-label="Formatting toolbar"] > [role="group"]::after {
    content: attr(data-dp-ribbon-group);
    position: absolute;
    left: 2px;
    right: 2px;
    bottom: 4px;
    text-align: center;
    color: #9298a1;
    font-size: 9px;
    line-height: 10px;
    letter-spacing: .03em;
    pointer-events: none;
  }
  [role="toolbar"][aria-label="Formatting toolbar"] button {
    min-width: 29px !important;
    height: 29px !important;
    border-radius: 4px !important;
  }
  [role="toolbar"][aria-label="Formatting toolbar"] button:hover {
    background: #f3f4f6 !important;
  }
  [role="toolbar"][aria-label="Formatting toolbar"] [role="combobox"] {
    height: 29px !important;
    border-color: #d8dce1 !important;
    border-radius: 3px !important;
    background: #fff !important;
  }
  .layout-page {
    box-shadow: 0 1px 3px rgba(15, 23, 42, .11), 0 10px 28px rgba(15, 23, 42, .04) !important;
  }
  [role="status"][data-dp-recovery] {
    min-height: 36px !important;
    height: 36px !important;
    padding: 0 14px !important;
    display: flex !important;
    align-items: center !important;
    gap: 6px !important;
    color: #674233 !important;
    background: #fff4ef !important;
    border-bottom: 1px solid #f1d2c5 !important;
    font-size: 11px !important;
  }
  [role="status"][data-dp-recovery] button {
    height: 24px !important;
    padding: 0 9px !important;
    border-radius: 4px !important;
    border: 1px solid #edc2b0 !important;
    background: #fff !important;
    color: #a54420 !important;
    font-size: 11px !important;
  }
  [role="status"][aria-label="文档状态"] {
    height: 31px !important;
    min-height: 31px !important;
    background: #fff !important;
    border-top: 1px solid #e4e7ea !important;
  }
`
