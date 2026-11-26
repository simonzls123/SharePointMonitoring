// 本机演示：官方同款滚动查看器（DocxScrollViewer / PptxScrollViewer / XlsxViewer）。
// 只读、不发任何写请求；样本来自 web/public/samples*（由 scripts/make-*-samples.* 生成）。
import { DocxScrollViewer } from '@silurus/ooxml/docx'
import { PptxScrollViewer } from '@silurus/ooxml/pptx'
import { XlsxViewer } from '@silurus/ooxml/xlsx'

const GROUPS = [
  { label: '带样式样本（验证排版）', dir: '/samples-styled/', files: ['styled-word.docx', 'styled-ppt.pptx', 'styled-excel.xlsx'] },
  { label: '50MB 大文件', dir: '/samples-large/', files: ['large-word.docx', 'large-ppt.pptx', 'large-excel-under-limit.xlsx', 'large-doc.pdf'] },
  { label: '损坏样本（原始）', dir: '/samples-broken/', files: ['broken-1-truncated-xml.docx', 'broken-2-malformed-xml.docx', 'broken-4-no-document.docx', 'broken-5-corrupt-zip.docx'] },
  { label: '损坏样本（修复副本）', dir: '/samples-repaired/', files: ['repaired-broken-1-truncated-xml.docx', 'repaired-broken-2-malformed-xml.docx'] },
  { label: '小样本', dir: '/samples/', files: ['smoke.docx', 'smoke.xlsx'] }
]
const $ = id => document.getElementById(id)
const sel = $('sel'), meta = $('meta'), stage = $('stage'), nav = $('nav')

for (const g of GROUPS) {
  const og = document.createElement('optgroup'); og.label = g.label
  for (const f of g.files) {
    const o = document.createElement('option'); o.value = g.dir + f
    o.textContent = `${g.label} / ${f}`; og.appendChild(o)
  }
  sel.appendChild(og)
}

let viewer = null, kind = '', pageTotal = 0, pageNo = 1, token = 0

function setNavVisible(v) { nav.style.display = v ? 'flex' : 'none' }
function updatePage() {
  const total = kind === 'docx' ? viewer?.pageCount : kind === 'pptx' ? viewer?.slideCount : 0
  if (total) pageTotal = total
  $('pageInfo').textContent = `${pageNo} / ${pageTotal || '?'}`
}
function updateScale() {
  const s = viewer?.getScale?.()
  if (typeof s === 'number') $('scaleInfo').textContent = Math.round(s * 100) + '%'
}
function cleanup() {
  try { viewer?.destroy?.() } catch { }
  viewer = null; kind = ''; pageTotal = 0; pageNo = 1
  stage.innerHTML = ''
  stage.className = ''
  meta.textContent = ''
  setNavVisible(false)
  $('findHits').textContent = ''
}
async function head(url) {
  const r = await fetch(url, { method: 'HEAD' })
  return Number(r.headers.get('content-length') || 0)
}
/** 官方 demo 同款选项（gap/overscan/文本选择/页阴影/透明背景 + 页码/缩放回调） */
function scrollOpts(kindOf) {
  const base = {
    gap: 26, enableTextSelection: true, background: 'transparent',
    pageShadow: '0 2px 10px rgba(0,0,0,.18)',
    onScaleChange: () => updateScale(),
    onError: (e) => { meta.textContent += `\n渲染错误：${e?.message || e}` }
  }
  if (kindOf === 'docx') base.onVisiblePageChange = (i, total) => { pageNo = i + 1; pageTotal = total; updatePage() }
  else base.onVisibleSlideChange = (i, total) => { pageNo = i + 1; pageTotal = total; updatePage() }
  return base
}

async function open_(url) {
  const my = ++token
  cleanup()
  const name = url.split('/').pop()
  const ext = (name.split('.').pop() || '').toLowerCase()
  const sizeMb = (await head(url) / 1024 / 1024).toFixed(1)
  if (my !== token) return
  meta.textContent = `文件：${name}　大小：${sizeMb} MB　状态：加载中…`
  const t0 = performance.now()
  try {
    if (ext === 'docx' || ext === 'pptx') {
      kind = ext
      stage.className = ''
      viewer = ext === 'docx'
        ? new DocxScrollViewer(stage, scrollOpts('docx'))
        : new PptxScrollViewer(stage, scrollOpts('pptx'))
      await viewer.load(url)
      if (my !== token) return
      pageTotal = ext === 'docx' ? viewer.pageCount : viewer.slideCount
      pageNo = 1
      setNavVisible(true); updatePage(); updateScale()
      $('findBox').style.display = ''
      meta.textContent = `文件：${name}　类型：${ext === 'docx' ? 'Word' : 'PPT'}　共 ${pageTotal} 页　` +
        `首屏 ${Math.round(performance.now() - t0)} ms　（连续滚动 · 缩放 · 跳页 · 查找）`
      return
    }
    if (ext === 'xlsx' || ext === 'xlsm') {
      kind = 'xlsx'
      stage.className = ''
      viewer = new XlsxViewer(stage, { showZoomSlider: true })
      await viewer.load(url)
      if (my !== token) return
      setNavVisible(false)
      meta.textContent = `文件：${name}　类型：Excel　工作表：${(viewer.sheetNames || []).join(', ')}　` +
        `加载 ${Math.round(performance.now() - t0)} ms（自带工作表标签 + 缩放滑杆）`
      return
    }
    if (ext === 'pdf') {
      stage.className = 'plain'
      const ifr = document.createElement('iframe')
      ifr.id = 'pdfFrame'; ifr.src = url; stage.appendChild(ifr)
      const r = await fetch(url, { headers: { Range: 'bytes=0-1023' } })
      if (my !== token) return
      meta.textContent = `文件：${name}　类型：PDF（浏览器原生）　Range 返回 ${r.status}（206=流式）　首块 ${(await r.arrayBuffer()).byteLength} 字节`
      return
    }
    if (['png', 'jpg', 'jpeg', 'gif', 'webp'].includes(ext)) {
      stage.className = 'plain'
      const img = document.createElement('img'); img.src = url; img.style.maxWidth = '100%'
      stage.appendChild(img)
      meta.textContent = `文件：${name}　类型：图片`
      return
    }
    if (['txt', 'log', 'csv', 'md', 'json'].includes(ext)) {
      stage.className = 'plain'
      const pre = document.createElement('pre'); pre.id = 'txt'
      pre.textContent = await (await fetch(url)).text()
      if (my !== token) return
      stage.appendChild(pre)
      meta.textContent = `文件：${name}　类型：文本`
      return
    }
    stage.className = 'plain'
    meta.textContent = `文件：${name}　该格式不支持在线预览 → 产品里会直接下载`
    const a = document.createElement('a'); a.href = url; a.download = name; a.textContent = '下载 ' + name
    stage.appendChild(a)
  } catch (e) {
    if (my !== token) return
    const msg = String(e?.message || e)
    meta.textContent = `文件：${name}　❌ 预览失败：${msg}` +
      (/resource limit exceeded/i.test(msg) ? '（Excel 超 25 万单元格 → 产品里改为下载）' : '') +
      (/page size must be positive/i.test(msg) ? '（文件损坏 → 产品里先尝试修复预览，失败则下载）' : '')
  }
}

/* —— 工具栏动作 —— */
$('btnZoomIn').onclick = () => { viewer?.zoomIn?.(); setTimeout(updateScale, 60) }
$('btnZoomOut').onclick = () => { viewer?.zoomOut?.(); setTimeout(updateScale, 60) }
$('btnFitWidth').onclick = () => { viewer?.fitWidth?.(); setTimeout(updateScale, 120) }
$('btnFitPage').onclick = () => { viewer?.fitPage?.(); setTimeout(updateScale, 120) }
async function goto(page) {
  if (!viewer) return
  const n = Math.max(1, Math.min(page, pageTotal || page))
  if (kind === 'docx') await viewer.scrollToPage?.(n - 1)
  else if (kind === 'pptx') await viewer.scrollToSlide?.(n - 1)
  pageNo = n; updatePage()
}
$('btnPrev').onclick = () => goto(pageNo - 1)
$('btnNext').onclick = () => goto(pageNo + 1)
$('btnJump').onclick = () => goto(Number($('jumpTo').value || 1))
$('btnFind').onclick = async () => {
  const q = $('findText').value
  if (!q) { viewer?.clearFind?.(); $('findHits').textContent = ''; return }
  const hits = await viewer?.findText?.(q)
  $('findHits').textContent = Array.isArray(hits) ? `命中 ${hits.length}` : ''
}
$('btnFindNext').onclick = async () => { await viewer?.findNext?.() }
$('btnFindPrev').onclick = async () => { await viewer?.findPrev?.() }
document.addEventListener('keydown', e => {
  if (e.target instanceof HTMLInputElement) return
  if (!kind) return
  if (e.key === 'PageDown') { e.preventDefault(); goto(pageNo + 1) }
  if (e.key === 'PageUp') { e.preventDefault(); goto(pageNo - 1) }
  if (e.key === 'ArrowDown' && e.altKey) goto(pageNo + 1)
})
$('btnLoad').onclick = () => open_(sel.value)
sel.onchange = () => open_(sel.value)
open_(sel.value)
