/**
 * 把 .mmd 源文件渲染成 PNG（供 docs 里的流程图使用）。
 *
 * 用法：node tools/shot/render-mermaid.js <input.mmd> <output.png> [width]
 * 说明：从 CDN 取 mermaid，用本机浏览器（优先系统 Edge / Chrome，其次 puppeteer 自带 Chromium）截图。
 */
const fs = require('fs')
const path = require('path')
const puppeteer = require('puppeteer')

const BROWSER_CANDIDATES = [
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
  'C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe'
]

function resolveBrowser() {
  const found = BROWSER_CANDIDATES.find(p => fs.existsSync(p))
  return found ? { executablePath: found } : {}   // 找不到就用 puppeteer 自带 Chromium
}

async function main() {
  const [inFile, outFile, widthArg] = process.argv.slice(2)
  if (!inFile || !outFile) {
    console.error('用法：node render-mermaid.js <input.mmd> <output.png> [width]')
    process.exit(2)
  }
  const width = Number(widthArg || 1800)
  const source = fs.readFileSync(inFile, 'utf8')

  const browser = await puppeteer.launch({ ...resolveBrowser(), args: ['--no-sandbox', '--disable-dev-shm-usage'] })
  try {
    const page = await browser.newPage()
    await page.setViewport({ width, height: 1200, deviceScaleFactor: 2 })
    await page.setContent(
      `<!doctype html><html><head><meta charset="utf-8">
       <style>body{margin:0;padding:16px;background:#fff;font-family:"Microsoft YaHei",Arial,sans-serif}
              #box{display:inline-block}</style></head>
       <body><div id="box"></div>
       <script type="module">
         import mermaid from 'https://cdn.jsdelivr.net/npm/mermaid@11/dist/mermaid.esm.min.mjs'
         mermaid.initialize({ startOnLoad:false, theme:'default', securityLevel:'loose',
                              flowchart:{ htmlLabels:true, curve:'basis' } })
         const src = ${JSON.stringify(source)}
         const { svg } = await mermaid.render('g', src)
         document.getElementById('box').innerHTML = svg
         // mermaid 默认给 svg 设 max-width:100%，在 inline-block 容器里会被压成任意宽度，
         // 这里显式按 viewBox 定尺寸，保证截图是 1:1 的原始大小。
         const el = document.querySelector('#box svg')
         const vb = el.viewBox.baseVal
         el.setAttribute('width', vb.width)
         el.setAttribute('height', vb.height)
         el.style.maxWidth = 'none'
         window.__done = true
       </script></body></html>`,
      { waitUntil: 'networkidle0' }
    )
    await page.waitForFunction('window.__done === true', { timeout: 60000 })
    const box = await page.$('#box')
    fs.mkdirSync(path.dirname(outFile), { recursive: true })
    await box.screenshot({ path: outFile })
    console.log('已生成: ' + outFile)
  } finally {
    await browser.close()
  }
}

main().catch(e => { console.error(e); process.exit(1) })
