// 50MB 级大文件预览压测：?fmt=docx|xlsx|pptx|pdf&file=/samples-large/xxx
// 记录：下载耗时、解析+渲染耗时、页数/表数/幻灯片数、canvas 是否真有内容、JS 堆前后占用。
const log = document.getElementById('log')
const stage = document.getElementById('stage')
const params = new URLSearchParams(location.search)
const fmt = params.get('fmt') || 'docx'
const file = params.get('file') || ''
// 默认不销毁渲染实例：跑完还要对整个页面/画布截图（?destroy=1 时才销毁，用于看释放后的堆占用）
const destroyAfter = params.get('destroy') === '1'
const rows = []
function note(k, v) { rows.push(`${k}=${v}`); log.textContent = rows.join('\n') }
function heapMb() {
  const m = performance.memory
  return m ? Math.round(m.usedJSHeapSize / 1024 / 1024) : -1
}
async function canvasInk(canvas) {
  if (!canvas || !canvas.width) return false
  const ctx = canvas.getContext('2d')
  const { data } = ctx.getImageData(0, 0, canvas.width, Math.min(120, canvas.height))
  for (let i = 0; i < data.length; i += 4) {
    if (data[i + 3] !== 0 && !(data[i] > 250 && data[i + 1] > 250 && data[i + 2] > 250)) return true
  }
  return false
}

async function run() {
  note('fmt', fmt)
  note('file', file)
  note('heap.before', heapMb())
  const t0 = performance.now()
  const tFetch0 = performance.now()
  const head = await fetch(file, { method: 'HEAD' })
  const size = Number(head.headers.get('content-length') || 0)
  note('file.sizeMB', (size / 1024 / 1024).toFixed(1))
  note('head.ms', Math.round(performance.now() - tFetch0))

  try {
    if (fmt === 'docx' || fmt === 'pptx') {
      const canvas = document.createElement('canvas')
      stage.appendChild(canvas)
      const mod = fmt === 'docx' ? await import('@silurus/ooxml/docx') : await import('@silurus/ooxml/pptx')
      note(`import.${fmt}`, 'OK')
      const tViewer = performance.now()
      const viewer = fmt === 'docx'
        ? new mod.DocxViewer(canvas, { wasmUrl: '/ooxml/docx_parser_bg.wasm', cjkFallback: 'sc' })
        : new mod.PptxViewer(canvas, { wasmUrl: '/ooxml/pptx_parser_bg.wasm' })
      const tLoad = performance.now()
      await viewer.load(file)
      note(`${fmt}.load.ms`, Math.round(performance.now() - tLoad))
      await new Promise(r => setTimeout(r, 500))
      note(`${fmt}.count`, fmt === 'docx' ? viewer.pageCount : viewer.slideCount)
      note(`${fmt}.firstRender.ms`, Math.round(performance.now() - tViewer))
      note(`${fmt}.canvasInk`, await canvasInk(canvas))
      const tTurn = performance.now()
      if (fmt === 'docx') { await viewer.nextPage(); await viewer.prevPage() } else { await viewer.nextSlide(); await viewer.prevSlide() }
      note(`${fmt}.pageTurn.ms`, Math.round(performance.now() - tTurn))
      note('heap.after', heapMb())
      if (destroyAfter) {
        viewer.destroy?.()
        await new Promise(r => setTimeout(r, 300))
        note('heap.afterDestroy', heapMb())
      }
    } else if (fmt === 'xlsx') {
      const box = document.createElement('div')
      box.id = 'xlsx-box'
      stage.appendChild(box)
      const mod = await import('@silurus/ooxml/xlsx')
      note('import.xlsx', 'OK')
      const viewer = new mod.XlsxViewer(box, { wasmUrl: '/ooxml/xlsx_parser_bg.wasm' })
      const tLoad = performance.now()
      await viewer.load(file)
      note('xlsx.load.ms', Math.round(performance.now() - tLoad))
      await new Promise(r => setTimeout(r, 800))
      note('xlsx.sheets', JSON.stringify(viewer.sheetNames || []))
      const canvases = box.querySelectorAll('canvas')
      note('xlsx.canvasCount', canvases.length)
      note('xlsx.canvasInk', canvases.length ? await canvasInk(canvases[0]) : false)
      note('heap.after', heapMb())
      if (destroyAfter) {
        viewer.destroy?.()
        note('heap.afterDestroy', heapMb())
      }
    } else if (fmt === 'pdf') {
      // 浏览器原生 PDF：先验证 Range（部分内容 206），再真正 iframe 打开并计时
      const r = await fetch(file, { headers: { Range: 'bytes=0-1023' } })
      note('pdf.range.status', r.status)
      note('pdf.range.bytes', (await r.arrayBuffer()).byteLength)
      const iframe = document.createElement('iframe')
      const tPdf = performance.now()
      const loaded = new Promise(res => { iframe.onload = () => res(true); setTimeout(() => res(false), 120000) })
      iframe.src = file
      stage.appendChild(iframe)
      note('pdf.iframe.loaded', await loaded)
      note('pdf.iframe.firstPaint.ms', Math.round(performance.now() - tPdf))
    }
  } catch (e) {
    note(`${fmt}.ERROR`, (e && e.message) || String(e))
  }
  note('total.ms', Math.round(performance.now() - t0))
  note('DONE', '1')
}
run()
