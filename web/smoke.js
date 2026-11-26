// 开发用冒烟脚本：验证 @silurus/ooxml 的 Rust/WASM 引擎能在浏览器里加载并渲染（不参与生产构建）。
// 结果写到 #log，便于 puppeteer 断言；同时把 canvas 是否真的画上内容也算进结果。
const log = document.getElementById('log')
const results = []
function note(k, v) { results.push(`${k}=${v}`); log.textContent = results.join('\n'); }

async function canvasHasInk(canvas) {
  const ctx = canvas.getContext('2d')
  if (!ctx || !canvas.width || !canvas.height) return false
  const { data } = ctx.getImageData(0, 0, canvas.width, Math.min(200, canvas.height))
  for (let i = 0; i < data.length; i += 4) {
    if (data[i + 3] !== 0 && !(data[i] > 250 && data[i + 1] > 250 && data[i + 2] > 250)) return true
  }
  return false
}

async function run() {
  try {
    const docxMod = await import('@silurus/ooxml/docx')
    note('import.docx', 'OK')
    const docx = new docxMod.DocxViewer(document.getElementById('docx-canvas'), {
      wasmUrl: '/ooxml/docx_parser_bg.wasm', cjkFallback: 'sc'
    })
    await docx.load('/samples/smoke.docx')
    await new Promise(r => setTimeout(r, 800))
    note('docx.pageCount', docx.pageCount)
    note('docx.canvasInk', await canvasHasInk(document.getElementById('docx-canvas')))
  } catch (e) {
    note('docx.ERROR', (e && e.message) || e)
  }

  try {
    const xlsxMod = await import('@silurus/ooxml/xlsx')
    note('import.xlsx', 'OK')
    const xlsx = new xlsxMod.XlsxViewer(document.getElementById('xlsx-box'), { wasmUrl: '/ooxml/xlsx_parser_bg.wasm' })
    await xlsx.load('/samples/smoke.xlsx')
    await new Promise(r => setTimeout(r, 800))
    note('xlsx.sheetNames', JSON.stringify(xlsx.sheetNames || []))
    const canvases = document.querySelectorAll('#xlsx-box canvas')
    note('xlsx.canvasCount', canvases.length)
    note('xlsx.canvasInk', canvases.length ? await canvasHasInk(canvases[0]) : false)
  } catch (e) {
    note('xlsx.ERROR', (e && e.message) || e)
  }
  note('SMOKE_DONE', '1')
}
run()
