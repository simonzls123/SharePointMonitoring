/**
 * 逐页逐页签截图 + 布局体检（不看代码，直接看渲染结果）。
 *
 * 用法（默认起本地 vite dev，把 /api 代理到现场中心）：
 *   cd web && node scripts/shots-pages.mjs
 *   $env:UI_URL='http://192.0.2.3:5000'; node scripts/shots-pages.mjs     # 直接体检已部署页面
 *
 * 输出：
 *   output/playwright/pages/<NN>-<page>[-<tab>].png
 *   控制台汇总：每页/每页签的「首屏高度 vs 视口」「是否需要滚动」「表格是否横向溢出」「控制台错误」
 */
import { createServer } from 'vite'
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const target = process.env.UI_API_TARGET || 'http://192.0.2.3:5000'
const deployedUrl = process.env.UI_URL || ''
const base = deployedUrl || 'http://127.0.0.1:5199'
const root = path.resolve(import.meta.dirname, '..')
const outDir = path.resolve(root, '..', 'output', 'playwright', 'pages')
fs.mkdirSync(outDir, { recursive: true })

// 每页要点的页签（按显示名匹配；匹配不到就跳过并记录）
const pages = [
  { path: '/overview', name: 'overview', tabs: ['概览', '服务器健康', '容量风险', '慢请求'] },
  { path: '/sites', name: 'sites', tabs: [] },
  { path: '/iis', name: 'iis', tabs: ['Top 慢请求', '慢请求明细'] },
  { path: '/traffic', name: 'traffic', tabs: ['概览', '用户排行', '工具行为'] },
  { path: '/server-health', name: 'server-health', tabs: ['服务器性能', '性能趋势', '应用池与服务', '错误中心'] },
  { path: '/sql', name: 'sql', tabs: ['连接与阻塞', '等待与 I/O', 'Top SQL', '索引与可用性'] },
  { path: '/reports', name: 'reports', tabs: ['日报', '周报', '月报', '容量风险', '拆分建议报告'] },
  { path: '/alerts', name: 'alerts', tabs: ['预警列表', '处理 SLA'] },
  { path: '/rules', name: 'rules', tabs: [] },
  { path: '/notification', name: 'notification', tabs: ['SMTP 服务器', '收件人', '发送记录'] },
  { path: '/agents', name: 'agents', tabs: ['Agent 列表', '日志采集进度'] },
  { path: '/user-audit', name: 'user-audit', tabs: ['概览', '访问热度', '操作明细'] },
  { path: '/restore', name: 'restore', tabs: [] },
  // 归档页 / 站点详情 / 归档预览也属于模块页面，纳入同样的布局体检
  { path: '/archive', name: 'archive', tabs: [] },
  { path: '/sites/13', name: 'site-detail', tabs: ['概览', '评分依据', '趋势', '压力与预警'] },
  { path: '/preview/ARC-20260921-297c34815e', name: 'preview', tabs: [] },
]

const server = deployedUrl ? null : await createServer({
  root,
  server: { port: 5199, strictPort: true, host: '127.0.0.1', proxy: { '/api': { target, changeOrigin: true } } }
})
if (server) { await server.listen(); console.log(`vite dev ready ${base} → api ${target}`) }

const browser = await chromium.launch({ channel: 'msedge', headless: true })
const ctx = await browser.newContext({ viewport: { width: 1600, height: 950 } })
const rows = []

for (let i = 0; i < pages.length; i++) {
  const p = pages[i]
  const page = await ctx.newPage()
  const problems = []
  page.on('pageerror', (e) => problems.push('PAGEERROR ' + e.message))
  page.on('console', (m) => { if (m.type() === 'error' && !/favicon|Failed to load resource/.test(m.text())) problems.push('CONSOLE ' + m.text()) })

  await page.goto(`${base}/#${p.path}`, { waitUntil: 'domcontentloaded' })
  await page.waitForTimeout(3200)

  const shots = []
  const measures = []
  const takeShot = async (label) => {
    const file = path.join(outDir, `${String(i + 1).padStart(2, '0')}-${p.name}${label ? '-' + label.replace(/[^\w\u4e00-\u9fa5]+/g, '_') : ''}.png`)
    await page.screenshot({ path: file })
    const m = await page.evaluate(() => {
      // 真正的滚动容器是 el-main（内容区），不是 body —— 量 body 会永远显示"✓一屏"，没有参考价值
      const main = document.querySelector('.el-main') || document.documentElement
      const tables = Array.from(document.querySelectorAll('.el-table'))
      // el-table 自身永远不溢出（内部 wrapper 才滚），要量 body/header wrapper 才有意义
      const wraps = Array.from(document.querySelectorAll('.el-table__body-wrapper, .el-table__header-wrapper'))
      const overflow = wraps.filter((w) => w.scrollWidth > w.clientWidth + 2).length
      const tabCount = document.querySelectorAll('.el-tabs__item').length
      const hasSearch = !!document.querySelector('.ps-search, input[placeholder*="搜索"], input[placeholder*="查询"]')
      const hasPager = !!document.querySelector('.el-pagination')
      const pager = document.querySelector('.el-pagination')
      const pagerVisible = !!pager && pager.getBoundingClientRect().bottom <= window.innerHeight + 2
      const bodyWrap = document.querySelector('.el-table__body-wrapper')
      // 表格体底部是否被裁掉（分页器压住最后一行时也认为被裁）
      const t = document.querySelector('.el-table')
      const tableBottomCut = !!t && t.getBoundingClientRect().bottom > window.innerHeight + 2
      // 短文本被裁：标签/数字/状态这类短内容被列宽挤掉（长 URL 走 tooltip 属正常，不计）
      const cutCells = Array.from(document.querySelectorAll('.el-table__body td .cell'))
        .filter((c) => c.scrollWidth > c.clientWidth + 2 && c.innerText.trim().length > 0 && c.innerText.trim().length <= 18)
        .map((c) => c.innerText.trim())
      return {
        scrollH: main.scrollHeight, viewH: main.clientHeight,
        tables: tables.length, overflowTables: overflow, tabs: tabCount, hasSearch, hasPager,
        pagerVisible, tableInnerScroll: !!bodyWrap && bodyWrap.scrollHeight > bodyWrap.clientHeight + 2,
        tableBottomCut, cutCells,
      }
    })
    measures.push({ label: label || '默认', ...m })
    shots.push(path.basename(file))
  }

  await takeShot('')
  for (const tab of p.tabs) {
    try {
      await page.getByRole('tab', { name: new RegExp(tab.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')) }).first().click({ timeout: 4000 })
      await page.waitForTimeout(1500)
      await takeShot(tab)
    } catch {
      problems.push(`找不到页签「${tab}」`)
    }
  }
  rows.push({ page: p.path, shots, measures, problems })
  await page.close()
}

console.log('\n===== 布局体检 =====')
for (const r of rows) {
  console.log(`\n${r.page}`)
  for (const m of r.measures) {
    const needScroll = m.scrollH > m.viewH * 1.05
    const cut = m.cutCells.length ? ` ⚠短文本被裁: ${[...new Set(m.cutCells)].slice(0, 6).join(' / ')}` : ''
    console.log(`  [${m.label}] 内容区=${m.scrollH}/${m.viewH}${needScroll ? ' ⚠需滚动' : ' ✓一屏'} | 表格内滚=${m.tableInnerScroll ? '有' : '无'} | 分页在首屏=${m.pagerVisible ? '是' : '否'} | 表格=${m.tables}(横向溢出 ${m.overflowTables}${m.tableBottomCut ? ' ⚠表底被裁' : ''}) | 页签=${m.tabs} | 搜索=${m.hasSearch ? '有' : '无'} | 分页=${m.hasPager ? '有' : '无'}${cut}`)
  }
  if (r.problems.length) for (const x of [...new Set(r.problems)].slice(0, 5)) console.log('  ⚠ ' + x)
}
console.log(`\n截图目录: ${outDir}`)
await browser.close()
if (server) await server.close()
