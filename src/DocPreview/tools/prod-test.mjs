/**
 * DocPreview 生产级测试 + **逐步截图留证**。
 *
 * 用法：
 *   node prod-test.mjs <docPreviewBase> <businessFilesBase> <apiKey> [outDir]
 * 例：
 *   node prod-test.mjs http://192.0.2.3:8080 http://192.0.2.3:5199/files <key> D:\...\images\docpreview-19-prod
 *
 * 产出：
 *   <outDir>/<场景>/<步骤>.png     每一步一张截图
 *   <outDir>/manifest.json         结构化证据（每步的时间/健康状态/页码/缩放/命中数…）
 *   <outDir>/报告.md               可直接阅读的逐步图文报告（脚本生成）
 *
 * 场景覆盖：现代格式 4 种、老格式 3 种（含缓存命中）、损坏修复、不可读降级、文本兜底、
 *          编辑写回全链路、并发转换（含 /health 实时并发数）、健康检查与自测页、SharePoint 回归。
 */
import { createRequire } from 'node:module'
import { mkdirSync, writeFileSync, existsSync } from 'node:fs'
import path from 'node:path'

const require = createRequire(import.meta.url)
const repo = path.resolve(new URL('.', import.meta.url).pathname.slice(1), '..', '..', '..')
const puppeteer = require(path.join(repo, 'tools', 'shot', 'node_modules', 'puppeteer'))

const BASE = (process.argv[2] || 'http://192.0.2.3:8080').replace(/\/$/, '')
const FILES = (process.argv[3] || 'http://192.0.2.3:5199/files').replace(/\/$/, '')
const KEY = process.argv[4] || 'dev-key-change-me'
const OUT = process.argv[5] || path.join(repo, 'docs', 'prd-archive-agent', 'images', 'docpreview-19-prod')
const SHAREPOINT = process.argv[6] || 'http://192.0.2.3/'

const BROWSERS = [
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe'
]

const manifest = { base: BASE, files: FILES, startedAt: new Date().toISOString(), scenarios: [] }

const sleep = (ms) => new Promise((r) => setTimeout(r, ms))

/**
 * 读取页面"到底渲染出了什么"——这是本测试最关键的断言依据：
 * 光有选择器不等于画出了内容（例如兜底卡片也算"有元素"），所以这里直接量 canvas 墨迹像素等。
 */
async function probeRender(page) {
  return page.evaluate(() => {
    const canvas = document.querySelector('#host canvas')
    let ink = -1, size = ''
    if (canvas) {
      size = canvas.width + 'x' + canvas.height
      try {
        const ctx = canvas.getContext('2d')
        const rows = Math.min(400, canvas.height)
        const d = ctx.getImageData(0, 0, canvas.width, rows).data
        let n = 0
        for (let i = 0; i < d.length; i += 4) if (d[i] < 245 || d[i + 1] < 245 || d[i + 2] < 245) n++
        ink = n / (d.length / 4)
      } catch { ink = -2 }
    }
    const textEl = document.querySelector('.dp-text')
    return {
      canvas: !!canvas,
      canvasSize: size,
      canvasInk: Number(ink.toFixed(4)),
      pdfFrame: !!document.querySelector('iframe.dp-frame'),
      editorFrame: !!document.getElementById('editorFrame'),
      textLen: textEl ? textEl.textContent.trim().length : 0,
      fallbackCard: !!document.querySelector('.dp-center-card'),
      overlay: !!document.getElementById('overlay'),
      badge: (document.getElementById('badges')?.innerText || '').replace(/\s+/g, ' ').trim(),
      banner: (document.querySelector('.dp-banner')?.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 100),
      pageInfo: (document.getElementById('pageInfo')?.textContent || '').trim(),
      saveState: (document.getElementById('saveText')?.textContent || '').trim(),
      bodyText: document.body.innerText.slice(0, 400)
    }
  }).catch(() => null)
}

/** 按预期类型判定这一步是否"真的渲染出来了" */
function judge(expect, s) {
  if (!s) return { ok: false, why: '无法读取页面状态' }
  switch (expect) {
    case 'doc':
      if (!s.canvas) return { ok: false, why: '没有 canvas 元素' }
      if (s.canvasInk < 0.005) return { ok: false, why: `canvas 基本空白（墨迹 ${(s.canvasInk * 100).toFixed(2)}%）` }
      return { ok: true, why: `canvas ${s.canvasSize}，墨迹 ${(s.canvasInk * 100).toFixed(2)}%` }
    case 'pdf':
      return s.pdfFrame ? { ok: true, why: 'PDF iframe 已挂载' } : { ok: false, why: '没有 PDF iframe' }
    case 'text':
      return s.textLen > 0 ? { ok: true, why: `文本 ${s.textLen} 字` } : { ok: false, why: '文本区域为空' }
    case 'loading':
      return s.overlay ? { ok: true, why: '加载/转换中遮罩可见（符合预期）' } : { ok: false, why: '期望看到加载态，但没有遮罩' }
    case 'fallback':
      return s.fallbackCard ? { ok: true, why: '降级卡片已显示（符合预期）' } : { ok: false, why: '期望降级卡片，实际没有' }
    case 'json':
      return /"status"|"conversion"/.test(s.bodyText) ? { ok: true, why: 'JSON 已显示' } : { ok: false, why: '页面上不是 JSON' }
    case 'editor':
      return s.editorFrame ? { ok: true, why: '编辑器 iframe 已挂载' } : { ok: false, why: '编辑器 iframe 缺失' }
    case 'any':
    default:
      return { ok: true, why: '（不判定）' }
  }
}

async function createSession(body) {
  const r = await fetch(`${BASE}/api/sessions`, {
    method: 'POST',
    headers: { 'X-Api-Key': KEY, 'Content-Type': 'application/json' },
    body: JSON.stringify(body)
  })
  const json = await r.json().catch(() => ({}))
  if (!r.ok) throw new Error(`建会话失败 HTTP ${r.status} ${JSON.stringify(json)}`)
  return json
}

/** 一次会话 + 一个页面；steps 里的每个函数返回 { note, data } */
function scenario(id, title, builder) {
  return { id, title, builder }
}

const SCENARIOS = [
  scenario('S01-word', '现代 Word（.docx）只读预览', async (ctx) => {
    const s = await ctx.open('report.docx')
    return [
      { shot: '01-loading', note: '打开 viewer（首屏加载态）', expect: 'loading', do: async () => { } },
      { shot: '02-rendered', note: '文档渲染完成', expect: 'doc', do: async () => ctx.waitRender() },
      { shot: '03-find', note: '查找命中（Ctrl+F 输入关键字）', expect: 'doc', do: async () => {
          await ctx.click('#findBtn')
          await ctx.type('#findInput', '归档')
          await ctx.page.keyboard.press('Enter')
          await sleep(900)
        } },
      { shot: '04-next-page', note: '翻到第 2 页（连续滚动 + 平滑跳页）', expect: 'doc', do: async () => {
          await ctx.click('#findClose')
          await ctx.click('#nextBtn')
          await sleep(1400)
        } },
      { shot: '05-zoom-fit', note: '缩放：放大 + 适应宽度', expect: 'doc', do: async () => {
          await ctx.click('#zoomIn'); await sleep(400)
          await ctx.click('#fitWidth'); await sleep(900)
        } }
    ]
  }),

  scenario('S02-excel', '现代 Excel（.xlsx）只读预览', async (ctx) => {
    const s = await ctx.open('sheet.xlsx')
    return [
      { shot: '01-loading', note: '打开 viewer（加载态）', expect: 'loading', do: async () => { } },
      { shot: '02-rendered', note: '工作表渲染完成（自带标签栏 + 缩放滑杆）', expect: 'doc', do: async () => ctx.waitRender() },
      { shot: '03-find', note: '查找命中', expect: 'doc', do: async () => {
          await ctx.click('#findBtn')
          await ctx.type('#findInput', '项目')
          await ctx.page.keyboard.press('Enter')
          await sleep(900)
        } }
    ]
  }),

  scenario('S03-ppt', '现代 PPT（.pptx）只读预览', async (ctx) => {
    const s = await ctx.open('deck.pptx')
    return [
      { shot: '01-loading', note: '打开 viewer（加载态）', expect: 'loading', do: async () => { } },
      { shot: '02-rendered', note: '幻灯片渲染完成', expect: 'doc', do: async () => ctx.waitRender() },
      { shot: '03-next-slide', note: '翻到下一页', expect: 'doc', do: async () => { await ctx.click('#nextBtn'); await sleep(1400) } }
    ]
  }),

  scenario('S04-pdf-60mb', '大文件 PDF（60MB，浏览器原生 + Range）', async (ctx) => {
    const s = await ctx.open('big.pdf')
    return [
      { shot: '01-loading', note: '打开 viewer（服务端回源 60MB 中）', expect: 'loading', do: async () => { } },
      { shot: '02-rendered', note: 'PDF 首屏渲染（浏览器原生 viewer，夹具内容是随机噪声大图，属正常）', expect: 'pdf', do: async () => {
          await ctx.page.waitForSelector('iframe.dp-frame', { timeout: 120000 })
          await sleep(2500)
        } },
      { shot: '03-scrolled', note: '向下滚动（分页流式加载）', expect: 'pdf', do: async () => {
          const frame = ctx.page.frames().find((f) => f.url().includes('/content'))
          if (frame) { await frame.evaluate(() => window.scrollBy(0, 1200)).catch(() => { }) }
          await ctx.page.evaluate(() => { const f = document.querySelector('iframe.dp-frame'); if (f) f.contentWindow?.scrollBy?.(0, 1200) }).catch(() => { })
          await sleep(1500)
        } }
    ]
  }),

  scenario('S05-legacy-doc', '老格式 .doc → 服务端转换为 docx 后预览（含缓存命中）', async (ctx) => {
    // 要截到"转换中"的真实画面，必须先清掉这个文件的转换缓存（否则是缓存命中，秒开）
    await ctx.clearConvertCache(['legacy.doc'])
    const s = await ctx.open('legacy.doc')
    return [
      { shot: '01-converting', note: '首次打开：服务端正在转换（页面显示进度与说明）', expect: 'loading', do: async () => {
          await sleep(1200)
        } },
      { shot: '02-converted', note: '转换完成：顶部出现「已转换」徽标 + 说明横幅', expect: 'doc', do: async () => ctx.waitRender() },
      { shot: '03-find', note: '转换后的文档同样支持查找', expect: 'doc', do: async () => {
          await ctx.click('#findBtn'); await ctx.type('#findInput', '夹具'); await ctx.page.keyboard.press('Enter'); await sleep(900)
        } },
      { shot: '04-cache-hit', note: '第二次打开同一文件：走 SHA256 缓存，秒开（仍在「已转换」态）', expect: 'doc', do: async () => {
          const t0 = Date.now()
          await ctx.page.goto(ctx.viewerUrlOf(s), { waitUntil: 'domcontentloaded' })
          await ctx.waitRender()
          ctx.mark('第二次打开耗时(ms)', Date.now() - t0)
        } }
    ]
  }),

  scenario('S06-legacy-xls', '老格式 .xls → xlsx 后预览', async (ctx) => {
    await ctx.clearConvertCache(['legacy.xls'])
    const s = await ctx.open('legacy.xls')
    return [
      { shot: '01-converting', note: '首次打开：转换中', expect: 'loading', do: async () => { await sleep(1000) } },
      { shot: '02-converted', note: '转换完成并渲染', expect: 'doc', do: async () => ctx.waitRender() }
    ]
  }),

  scenario('S07-legacy-ppt', '老格式 .ppt → pptx 后预览', async (ctx) => {
    await ctx.clearConvertCache(['legacy.ppt'])
    const s = await ctx.open('legacy.ppt')
    return [
      { shot: '01-converting', note: '首次打开：转换中', expect: 'loading', do: async () => { await sleep(1000) } },
      { shot: '02-converted', note: '转换完成并渲染', expect: 'doc', do: async () => ctx.waitRender() },
      { shot: '03-next-slide', note: '翻页（转换后仍是标准查看器体验）', expect: 'doc', do: async () => { await ctx.click('#nextBtn'); await sleep(1200) } }
    ]
  }),

  scenario('S08-broken-docx', '损坏 Word：体检 → 修复链 → 抢救预览', async (ctx) => {
    // 修复结果也有缓存：清掉才能截到"体检/抢救中"的过程
    const { existsSync, rmSync, readdirSync } = await import('node:fs')
    const repairDir = process.env.DOCPREVIEW_REPAIR_CACHE
    if (repairDir && existsSync(repairDir)) {
      // 修复缓存是可再生的，整目录清空（只为截到"体检/抢救中"的过程画面）
      for (const sub of readdirSync(repairDir)) {
        const dir = path.join(repairDir, sub)
        for (const f of readdirSync(dir)) rmSync(path.join(dir, f), { force: true })
      }
    }
    const s = await ctx.open('broken-truncated.docx')
    return [
      { shot: '01-checking', note: '打开损坏文件：服务端体检/抢救中', expect: 'loading', do: async () => { await sleep(1200) } },
      { shot: '02-salvaged', note: '抢救成功：抢出的文本 + 橙色「抢救预览」提示', expect: 'doc', do: async () => ctx.waitRender() }
    ]
  }),

  scenario('S09-unreadable', '结构损坏不可读：明确降级为下载', async (ctx) => {
    const s = await ctx.open('broken-no-doc.docx')
    return [
      { shot: '01-open', note: '打开（该文件缺少主部件，无法抢救）', expect: 'loading', do: async () => { await sleep(1200) } },
      { shot: '02-download-fallback', note: '降级卡片：说明原因 + 下载按钮（绝不假装能预览）', expect: 'fallback', do: async () => {
          await ctx.page.waitForSelector('.dp-center-card', { timeout: 60000 })
          await sleep(600)
        } }
    ]
  }),

  scenario('S10-text-fallback', '扩展名与内容不符（其实是纯文本）：按文本预览', async (ctx) => {
    const s = await ctx.open('fake.docx')
    return [
      { shot: '01-open', note: '打开被改名的 txt', expect: 'loading', do: async () => { await sleep(1000) } },
      { shot: '02-rendered', note: '识别为文本并预览（不等 LibreOffice、不报 500）', expect: 'text', do: async () => {
          await ctx.page.waitForSelector('.dp-text', { timeout: 60000 })
          await sleep(400)
        } }
    ]
  }),

  scenario('S11-editor-writeback', '编辑 + 写回业务系统（真实敲字 → 自动保存 → PUT）', async (ctx) => {
    const body = { name: 'writeback.docx', readUrl: `${FILES}/writeback.docx`, writeUrl: `${FILES}/writeback.docx`, user: 'CONTOSO\\svc-monitoring', mode: 'edit' }
    const s = await createSession(body)
    const page = await ctx.newPage(ctx.editorUrlOf(s))
    const before = await ctx.fetchSha('writeback.docx')
    let editor = null
    return [
      { shot: '01-editor-loading', note: '打开编辑页（先取回文档再挂载编辑器）', expect: 'any', do: async () => { await sleep(1200) } },
      { shot: '02-editor-ready', note: '编辑器就绪：Word 式工具栏 / 标尺 / 状态栏', expect: 'editor', do: async () => {
          await page.waitForSelector('#editorFrame', { timeout: 30000 })
          for (let i = 0; i < 60 && !editor; i++) {
            await sleep(1000)
            editor = page.frames().find((f) => f.url().includes('/vendor/casual/embed/embed.html'))
          }
          if (!editor) throw new Error('编辑器 iframe 未挂载')
          await editor.waitForSelector('.docx-editor', { timeout: 60000 })
          await sleep(1500)
        } },
      { shot: '03-typing', note: '在正文里真实输入内容（标记文字）', expect: 'editor', do: async () => {
          const mk = '【生产级测试 ' + new Date().toISOString().slice(11, 19) + '】'
          ctx.mark('输入内容', mk)
          const area = await editor.$('.ProseMirror, [contenteditable="true"], .docx-editor')
          await area.click()
          await page.keyboard.press('End')
          await page.keyboard.type(mk, { delay: 30 })
          await sleep(800)
        } },
      { shot: '04-saved', note: '自动保存：状态条变为「已写回业务系统」', expect: 'editor', do: async () => {
          for (let i = 0; i < 60; i++) {
            await sleep(1000)
            const t = await page.$eval('#saveText', (el) => el.textContent).catch(() => '')
            if (/已写回|已保存/.test(t)) { ctx.mark('保存状态', t); break }
          }
          // 编辑器若报错，把原始错误一并记下来（取证用，不掩盖）
          const err = await page.evaluate(() => document.documentElement.dataset.editorError || '').catch(() => '')
          if (err) ctx.mark('编辑器错误信息', String(err).slice(0, 300))
          await sleep(800)
        } },
      { shot: '05-writeback-verified', note: '回业务侧核对：文件内容确实变了（改前/改后 SHA256）', expect: 'editor', do: async () => {
          const after = await ctx.fetchSha('writeback.docx')
          ctx.mark('改前 SHA256', before.slice(0, 16))
          ctx.mark('改后 SHA256', after.slice(0, 16))
          ctx.mark('内容已变化', after !== before ? '是' : '否')
          if (after === before) throw new Error('写回后业务侧文件内容没有变化')
        } }
    ]
  }),

  scenario('S12-concurrency', '并发转换治理：6 个不同老格式同时打开，实时观察 activeJobs', async (ctx) => {
    const files = ['concurrent-1.doc', 'concurrent-2.xls', 'concurrent-3.ppt', 'concurrent-4.doc', 'concurrent-5.xls', 'concurrent-6.ppt']
    // 先清掉这几个夹具的转换缓存，否则测到的是缓存命中而不是并发治理
    const cleared = await ctx.clearConvertCache(files)
    if (cleared) ctx.mark('测试前清理的转换缓存产物数', String(cleared))
    const sessions = []
    for (const f of files) sessions.push(await createSession({ name: f, readUrl: `${FILES}/${f}`, user: 'CONTOSO\\svc-monitoring', mode: 'view' }))
    const pages = []
    const healthPage = await ctx.newPage(`${BASE}/health`)
    return [
      { shot: '01-before', note: '并发开始前 /health（activeJobs=0）', expect: 'json', do: async () => { await sleep(500) } },
      { shot: '02-converting', note: '6 个请求同时打进去，/health 实时显示 activeJobs（上限 2）', expect: 'json', do: async () => {
          const goto = sessions.map(async (s, i) => {
            const p = await ctx.browser.newPage()
            pages.push(p)
            await p.goto(BASE + s.viewerUrl, { waitUntil: 'domcontentloaded' }).catch(() => { })
          })
          await Promise.all(goto)
          // 抓并发峰值
          let peak = 0
          for (let i = 0; i < 24; i++) {
            const h = await (await fetch(`${BASE}/health`)).json().catch(() => null)
            if (h?.conversion) peak = Math.max(peak, h.conversion.activeJobs)
            await healthPage.reload({ waitUntil: 'domcontentloaded' }).catch(() => { })
            await sleep(400)
          }
          ctx.mark('采样到的 activeJobs 峰值', String(peak))
          ctx.mark('MaxConcurrent 配置', '2')
        } },
      { shot: '03-loading-pages', note: '其中一页仍在转换（页面显示进度，其余排队）', expect: 'json', do: async () => {
          const p = pages[pages.length - 1]
          if (p) await p.screenshot({ path: path.join(ctx.dir, '03b-converting-page.png') })
        } },
      { shot: '04-all-rendered', note: '全部 6 个页面最终都渲染成功（含转换结果）', expect: 'doc', do: async () => {
          for (const p of pages) {
            await p.waitForSelector('#host canvas', { timeout: 180000 }).catch(() => { })
          }
          await sleep(1200)
          const p = pages[0]
          if (p) { await p.bringToFront(); await p.screenshot({ path: path.join(ctx.dir, '04-first-page.png') }) }
          for (const p of pages) await p.close().catch(() => { })
          await healthPage.bringToFront()
          await healthPage.reload({ waitUntil: 'domcontentloaded' })
          await sleep(500)
        } }
    ]
  }),

  scenario('S13-health-and-console', '健康检查与对接自测页', async (ctx) => {
    return [
      { shot: '01-health-json', note: '/health：转换引擎、并发、缓存、白名单、编辑开关', expect: 'json', do: async () => {
          await ctx.page.goto(`${BASE}/health`, { waitUntil: 'domcontentloaded' })
          await sleep(600)
        } },
      { shot: '02-self-test-page', note: '/index.html：业务系统对接自测页（建会话 → 打开预览/编辑）', expect: 'any', do: async () => {
          await ctx.page.goto(`${BASE}/index.html`, { waitUntil: 'domcontentloaded' })
          await sleep(600)
        } }
    ]
  }),

  scenario('S14-sharepoint-regression', 'SharePoint 本体回归（确认部署未影响 SharePoint）', async (ctx) => {
    // SharePoint 站点要求 Windows 认证：浏览器直接开会卡在协商认证上，
    // 所以这里用服务端请求取"事实"，浏览器只截我们能控制的页面。
    const probe = async (url) => { try { const r = await fetch(url, { redirect: 'manual' }); return r.status } catch (e) { return 'ERR ' + String(e.message).slice(0, 40) } }
    return [
      { shot: '01-sp-site', note: 'SharePoint 站点仍在响应（匿名 → 401 要求认证，属正常）', expect: 'any', do: async () => {
          ctx.mark('SharePoint 匿名访问状态码', String(await probe(SHAREPOINT)))
          await ctx.page.goto(`${BASE}/index.html`, { waitUntil: 'domcontentloaded' }).catch(() => { })
          await sleep(600)
        } },
      { shot: '02-docpreview-alive', note: '同一台机器上 DocPreview 站点同时正常（两站点互不影响）', expect: 'json', do: async () => {
          await ctx.page.goto(`${BASE}/health`, { waitUntil: 'domcontentloaded' })
          await sleep(600)
          const health = await (await fetch(`${BASE}/health`)).json()
          ctx.mark('DocPreview 健康检查', health.status + ' / conversion=' + health.conversion.enabled)
        } }
    ]
  })
]

/* ------------------------------------------------------------------ 运行时上下文 */

async function run() {
  mkdirSync(OUT, { recursive: true })
  // 支持只重跑指定场景：DOCPREVIEW_PROD_ONLY=S13-health-and-console,S14-sharepoint-regression
  const only = (process.env.DOCPREVIEW_PROD_ONLY || '').split(',').map((s) => s.trim()).filter(Boolean)
  const list = only.length ? SCENARIOS.filter((s) => only.includes(s.id)) : SCENARIOS
  const browser = await puppeteer.launch({
    ...(BROWSERS.find((p) => existsSync(p)) ? { executablePath: BROWSERS.find((p) => existsSync(p)) } : {}),
    args: ['--no-sandbox', '--disable-dev-shm-usage'],
    defaultViewport: { width: 1440, height: 900, deviceScaleFactor: 1 }
  })

  let totalShots = 0
  try {
    for (const sc of list) {
      const dir = path.join(OUT, sc.id)
      mkdirSync(dir, { recursive: true })
      const ctx = createContext(browser, dir)
      const record = { id: sc.id, title: sc.title, steps: [], notes: {}, errors: [] }
      console.log(`\n=== ${sc.id} ${sc.title} ===`)
      try {
        // 有些场景（健康检查 / SharePoint 回归）不建会话，需要先给一个空闲页面
        if (!ctx.page) await ctx.newPage()
        const steps = await sc.builder(ctx)
        await ctx.page.screenshot({ path: path.join(dir, '00-initial.png') }).catch(() => { })
        for (const st of steps) {
          const t0 = Date.now()
          try { await st.do() } catch (e) { ctx.error(String(e && e.message || e)) }
          // 关键：截图前先量"到底渲染出了什么"，并按预期判定
          const state = await probeRender(ctx.page)
          const verdict = judge(st.expect || 'any', state)
          if (!verdict.ok) ctx.error(`[${st.shot}] 渲染判定失败：${verdict.why}`)
          const file = `${st.shot}.png`
          await ctx.page.bringToFront().catch(() => { })
          await ctx.page.screenshot({ path: path.join(dir, file) }).catch((e) => ctx.error('截图失败 ' + e.message))
          const step = {
            shot: file, note: st.note, expect: st.expect || 'any',
            renderOk: verdict.ok, renderWhy: verdict.why,
            ms: Date.now() - t0, state, ...ctx.snapshot()
          }
          record.steps.push(step)
          totalShots++
          console.log(`  [${verdict.ok ? 'OK ' : 'BAD'}] ${file}  ${st.note}（${step.ms}ms）→ ${verdict.why}`)
        }
      } catch (e) {
        ctx.error(String(e && e.message || e))
        console.log('  [FAIL] ' + e.message)
      } finally {
        record.notes = ctx.notes
        record.errors = ctx.errors
        manifest.scenarios.push(record)
        await ctx.close()
      }
    }
  } finally {
    await browser.close()
  }

  manifest.finishedAt = new Date().toISOString()
  // 支持"只重跑部分场景"：把本次结果合并进已有 manifest，而不是整体覆盖
  const manifestPath = path.join(OUT, 'manifest.json')
  if (only.length && existsSync(manifestPath)) {
    try {
      const previous = JSON.parse((await import('node:fs')).readFileSync(manifestPath, 'utf8'))
      const replaced = new Set(manifest.scenarios.map((s) => s.id))
      manifest.scenarios = [...previous.scenarios.filter((s) => !replaced.has(s.id)), ...manifest.scenarios]
        .sort((a, b) => a.id.localeCompare(b.id))
      manifest.startedAt = previous.startedAt || manifest.startedAt
    } catch { }
  }
  manifest.totalShots = manifest.scenarios.reduce((n, s) => n + s.steps.length, 0)
  writeFileSync(manifestPath, JSON.stringify(manifest, null, 2))
  writeFileSync(path.join(OUT, '报告.md'), renderReport(manifest))
  console.log(`\n完成：本次 ${totalShots} 张截图，manifest 共 ${manifest.totalShots} 张 → ${OUT}`)
  const failed = manifest.scenarios.filter((s) => s.errors.length > 0)
  if (failed.length) {
    console.log('有异常的场景：' + failed.map((s) => s.id).join(', '))
  }
}

function createContext(browser, dir) {
  const ctx = {
    browser,
    dir,
    page: null,
    health: '',
    healthData: null,
    notes: {},
    errors: [],
    mark(k, v) { this.notes[k] = v },
    error(msg) { this.errors.push(msg) },
    async newPage(url) {
      const p = await browser.newPage()
      // 任何一步都不允许把整个测试挂死：统一设置导航/元素超时
      p.setDefaultNavigationTimeout(25000)
      p.setDefaultTimeout(20000)
      p.on('console', (m) => { if (m.type() === 'error' && !/favicon|404/.test(m.text())) ctx.error('console: ' + m.text().slice(0, 160)) })
      p.on('pageerror', (e) => ctx.error('pageerror: ' + e.message))
      if (url) await p.goto(url, { waitUntil: 'domcontentloaded', timeout: 25000 })
        .catch((e) => ctx.error('goto ' + url + ' → ' + String(e.message).slice(0, 120)))
      ctx.page = p
      return p
    },
    async close() { if (ctx.page) await ctx.page.close().catch(() => { }) },
    viewerUrlOf(s) { return BASE + s.viewerUrl },
    editorUrlOf(s) { return BASE + s.editorUrl },
    async open(file) {
      const s = await createSession({ name: file, readUrl: `${FILES}/${file}`, user: 'CONTOSO\\svc-monitoring', mode: 'view' })
      const p = await ctx.newPage(BASE + s.viewerUrl)
      await sleep(150)   // 让加载态先出现，便于截"加载中"
      return s
    },
    async waitRender() {
      await ctx.page.waitForSelector('#host canvas, .dp-center-card, .dp-text', { timeout: 180000 })
      await sleep(1200)
    },
    async click(sel) { await ctx.page.click(sel).catch((e) => ctx.error('click ' + sel + ' 失败: ' + e.message)) },
    async type(sel, text) { await ctx.page.click(sel).catch(() => { }); await ctx.page.type(sel, text, { delay: 30 }).catch((e) => ctx.error('type ' + sel + ' 失败: ' + e.message)) },
    async fetchSha(name) {
      const buf = Buffer.from(await (await fetch(`${FILES}/${name}`)).arrayBuffer())
      const { createHash } = await import('node:crypto')
      return createHash('sha256').update(buf).digest('hex')
    },
    /** 清掉指定夹具的转换缓存（测试可重复性关键：缓存命中 ≠ 并发治理生效） */
    async clearConvertCache(names) {
      const cacheDir = process.env.DOCPREVIEW_CONVERT_CACHE
      if (!cacheDir) return 0
      const { existsSync, rmSync } = await import('node:fs')
      const { createHash } = await import('node:crypto')
      let cleared = 0
      for (const name of names) {
        try {
          const buf = Buffer.from(await (await fetch(`${FILES}/${name}`)).arrayBuffer())
          const sha = createHash('sha256').update(buf).digest('hex')
          for (const ext of ['.docx', '.xlsx', '.pptx', '.doc', '.xls', '.ppt']) {
            for (const variant of ['c', 'r1', 'r2']) {
              const p = path.join(cacheDir, sha.slice(0, 2), `${sha}-${variant}${ext}`)
              if (existsSync(p)) { rmSync(p, { force: true }); cleared++ }
            }
          }
        } catch { }
      }
      return cleared
    },
    snapshot() {
      return {
        health: ctx.health,
        healthNote: ctx.healthData?.note || '',
        badges: ctx.healthData?.badges || '',
        consoleErrors: ctx.errors.length
      }
    }
  }
  // 页面上的徽标/提示实时采集，随每步快照记录
  const origClick = ctx.click
  ctx.click = async (sel) => { await origClick.call(ctx, sel); await refreshMeta(ctx) }
  return ctx
}

async function refreshMeta(ctx) {
  try {
    const data = await ctx.page.evaluate(() => {
      const badges = document.getElementById('badges')
      const banner = document.querySelector('.dp-banner')
      return { badges: badges ? badges.innerText.replace(/\s+/g, ' ').trim() : '', note: banner ? banner.innerText.replace(/\s+/g, ' ').trim() : '' }
    })
    ctx.healthData = data
    ctx.health = data.badges
  } catch { }
}

function renderReport(m) {
  const lines = []
  lines.push('# DocPreview 生产级测试 · 逐步截图报告')
  lines.push('')
  lines.push(`> 目标服务：**${m.base}**　业务文件接口：${m.files}`)
  lines.push(`> 开始：${m.startedAt}　结束：${m.finishedAt}　截图总数：**${m.totalShots}**`)
  lines.push('')
  lines.push('每个场景都按操作步骤逐步截图，图片放在本目录下（相对路径可直接在仓库里查看）。')
  lines.push('')
  lines.push('## 场景总览')
  lines.push('')
  lines.push('| 场景 | 说明 | 步骤数 | 异常 |')
  lines.push('|---|---|---|---|')
  for (const s of m.scenarios) {
    lines.push(`| ${s.id} | ${s.title} | ${s.steps.length} | ${s.errors.length ? '⚠️ ' + s.errors.length : '无'} |`)
  }
  lines.push('')

  for (const s of m.scenarios) {
    lines.push(`## ${s.id} · ${s.title}`)
    lines.push('')
    if (Object.keys(s.notes).length) {
      lines.push('实测数据：')
      lines.push('')
      for (const [k, v] of Object.entries(s.notes)) lines.push(`- ${k}：**${v}**`)
      lines.push('')
    }
    for (const st of s.steps) {
      lines.push(`### ${s.id}/${st.shot.replace('.png', '')}`)
      lines.push('')
      lines.push(`${st.note}　${st.renderOk ? '✅ 渲染判定通过' : '❌ 渲染判定失败'}：${st.renderWhy || ''}`)
      lines.push('')
      lines.push(`![${s.id} ${st.shot}](${s.id}/${st.shot})`)
      lines.push('')
      const meta = []
      meta.push(`步骤耗时 ${st.ms}ms`)
      if (st.state) {
        const bits = []
        if (st.state.canvas) bits.push(`canvas ${st.state.canvasSize}（墨迹 ${(st.state.canvasInk * 100).toFixed(2)}%）`)
        if (st.state.pdfFrame) bits.push('PDF iframe 已挂载')
        if (st.state.textLen) bits.push(`文本 ${st.state.textLen} 字`)
        if (st.state.editorFrame) bits.push('编辑器 iframe 已挂载')
        if (st.state.fallbackCard) bits.push('降级卡片')
        if (st.state.overlay) bits.push('加载/转换遮罩')
        if (st.state.pageInfo) bits.push(`页码 ${st.state.pageInfo}`)
        if (st.state.saveState) bits.push(`编辑器状态「${st.state.saveState}」`)
        if (bits.length) meta.push('实测：' + bits.join('、'))
      }
      if (st.badges) meta.push(`页面徽标：${st.badges}`)
      if (st.healthNote) meta.push(`提示：${st.healthNote}`)
      if (st.consoleErrors) meta.push(`控制台错误累计：${st.consoleErrors}`)
      lines.push(meta.join(' ｜ '))
      lines.push('')
    }
    if (s.errors.length) {
      lines.push('> 异常记录：')
      for (const e of s.errors.slice(0, 12)) lines.push(`> - ${e}`)
      lines.push('')
    }
  }
  return lines.join('\n')
}

run().catch((e) => { console.error(e); process.exit(1) })
