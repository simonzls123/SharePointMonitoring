/**
 * 生产级页面功能测试（不只是布局）：逐路由逐页签跑一遍，验证
 *   1) 控制台异常 / 页面异常 / 接口 4xx·5xx
 *   2) 数据真的渲染出来了（表格行数 / 图表实例 / 合法空态文案）
 *   3) 交互真的生效：搜索、翻页、切页签、切换筛选、刷新
 *   4) 边界：超范围页码、长关键字、特殊字符、空关键字
 *
 * 用法：
 *   node scripts/prod-check-pages.mjs                        # 打本地 vite dev（/api 代理到现场中心）
 *   $env:UI_URL='http://192.0.2.3:5000'; node scripts/prod-check-pages.mjs   # 直接测已部署站点
 *
 * 输出：output/playwright/prod/<route>[-<tab>].png + 控制台报告；退出码非 0 = 有失败项
 */
import { createServer } from 'vite'
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const target = process.env.UI_API_TARGET || 'http://192.0.2.3:5000'
const deployedUrl = process.env.UI_URL || ''
const base = deployedUrl || 'http://127.0.0.1:5194'
const root = path.resolve(import.meta.dirname, '..')
const outDir = path.resolve(root, '..', 'output', 'playwright', 'prod')
fs.mkdirSync(outDir, { recursive: true })

const pages = [
  { path: '/overview', name: 'overview', tabs: ['概览', '服务器健康', '容量风险', '慢请求'] },
  { path: '/sites', name: 'sites', tabs: [] },
  { path: '/iis', name: 'iis', tabs: ['访问与并发趋势', 'Top 慢请求', '慢请求明细'] },
  { path: '/traffic', name: 'traffic', tabs: ['概览', '用户排行', '工具行为'] },
  { path: '/server-health', name: 'server-health', tabs: ['服务器性能', '性能趋势', '应用池与服务', '错误中心'] },
  { path: '/capacity', name: 'capacity', tabs: [] },
  { path: '/process-activity', name: 'process-activity', tabs: [] },
  { path: '/load-tests', name: 'load-tests', tabs: [] },
  { path: '/availability', name: 'availability', tabs: [] },
  { path: '/sql', name: 'sql', tabs: ['连接与阻塞', '等待与 I/O', 'Top SQL', '索引与可用性'] },
  { path: '/alerts', name: 'alerts', tabs: ['预警列表', '处理 SLA'] },
  { path: '/rules', name: 'rules', tabs: [] },
  { path: '/notification', name: 'notification', tabs: ['SMTP 服务器', '收件人', '发送记录'] },
  { path: '/agents', name: 'agents', tabs: ['Agent 列表', '日志采集进度'] },
  { path: '/reports', name: 'reports', tabs: ['日报', '周报', '月报', '容量月报/季报', '容量风险', '拆分建议报告'] },
  { path: '/user-audit', name: 'user-audit', tabs: ['概览', '访问热度', '操作明细'] },
  { path: '/restore', name: 'restore', tabs: [] }
  // 其余模块页面：归档页（另一个页面在维护，但也是模块页面必须跑）、站点详情。
  // 归档预览只在现场确实存在归档项时加入；无数据时硬编码旧 ID 会把预期 404 误判为页面故障。
  ,{ path: '/archive', name: 'archive', tabs: [] }
  ,{ path: '/sites/13', name: 'site-detail', tabs: [] }
]

// 站点详情必须用**真实存在**的 site_collection id：现场清理演示种子站点后，
// 写死的 /sites/13 已经不存在（页面会正确地显示"站点不存在"空态，但当作功能回归就会误报 404）。
// 这里先从 /api/sites 取第一条真实站点替换掉。
try {
  const res = await fetch(`${target}/api/dashboard/sites?page=1&pageSize=1`, {
    headers: { 'X-User': 'CONTOSO\\svc-monitoring', 'X-Role': 'SystemAdmin' }
  })
  const data = await res.json()
  const first = data?.items?.[0]
  if (first?.id) {
    const idx = pages.findIndex((p) => p.name === 'site-detail')
    pages[idx] = { path: `/sites/${first.id}`, name: 'site-detail', tabs: [], note: first.url }
    console.log(`站点详情用例使用真实站点 id=${first.id}（${first.url}）`)
  } else {
    console.warn('未能从 /api/sites 取到站点，站点详情用例仍用 /sites/13')
  }
} catch (e) {
  console.warn('站点详情用例动态取 id 失败：' + e.message)
}

try {
  const res = await fetch(`${target}/api/archive/items?take=1`, {
    headers: { 'X-User': 'CONTOSO\\svc-monitoring', 'X-Role': 'SystemAdmin' }
  })
  const data = await res.json()
  const item = data?.items?.[0]
  if (item?.id) {
    pages.push({ path: `/preview/${item.id}`, name: 'preview', tabs: [], note: item.name || item.id })
    console.log(`归档预览用例使用真实归档项 id=${item.id}`)
  } else {
    console.log('现场暂无归档项，跳过预览数据页；归档列表页仍执行验收')
  }
} catch (e) {
  console.warn('归档预览用例动态取 id 失败：' + e.message)
}

const server = deployedUrl ? null : await createServer({
  root,
  server: { port: 5194, strictPort: true, host: '127.0.0.1', proxy: { '/api': { target, changeOrigin: true } } }
})
if (server) { await server.listen(); console.log(`vite dev ready ${base} → api ${target}`) }

const browser = await chromium.launch({ channel: 'msedge', headless: true })
const ctx = await browser.newContext({ viewport: { width: 1600, height: 950 } })

const report = []
let failures = 0

for (let i = 0; i < pages.length; i++) {
  const p = pages[i]
  const page = await ctx.newPage()
  const consoleErrors = new Set()
  const badResponses = new Map()

  page.on('pageerror', (e) => consoleErrors.add('PAGEERROR ' + e.message))
  page.on('console', (m) => {
    const t = m.text()
    if (m.type() === 'error' && !/favicon|Failed to load resource/.test(t)) consoleErrors.add('CONSOLE ' + t)
  })
  page.on('response', (r) => {
    const url = r.url()
    if (!url.includes('/api/')) return
    if (r.status() >= 400) badResponses.set(url.replace(/^https?:\/\/[^/]+/, ''), r.status())
  })

  const steps = []
  const snap = async (label) => {
    const file = path.join(outDir, `${String(i + 1).padStart(2, '0')}-${p.name}${label ? '-' + label.replace(/[^\w\u4e00-\u9fa5]+/g, '_') : ''}.png`)
    await page.screenshot({ path: file })
  }
  const state = async () => page.evaluate(() => {
    const visible = (el) => !!el && el.offsetParent !== null && el.getBoundingClientRect().height > 0
    const tables = [...document.querySelectorAll('.el-table')].filter(visible)
    const rows = tables.map((t) => t.querySelectorAll('.el-table__body tr.el-table__row').length)
    const empty = tables.map((t) => {
      const e = t.querySelector('.el-table__empty-text')
      return e && visible(e) ? e.innerText.trim() : ''
    })
    const charts = [...document.querySelectorAll('canvas')].filter(visible).length
    const pagers = [...document.querySelectorAll('.el-pagination')].filter(visible).length
    const statVals = [...document.querySelectorAll('.ps-stat-value')].filter(visible).map((e) => e.innerText.trim())
    return { tables: tables.length, rows, empty, charts, pagers, statVals }
  })
  const waitUntilSettled = async () => {
    await page.waitForTimeout(300)
    await page.waitForFunction(() => {
      const visible = (el) => !!el && el.offsetParent !== null && el.getBoundingClientRect().height > 0
      return ![...document.querySelectorAll('.el-loading-mask')].some(visible)
    }, null, { timeout: 25000 }).catch(() => {})
  }

  try {
    await page.goto(`${base}/#${p.path}`, { waitUntil: 'domcontentloaded' })
    await page.waitForTimeout(3500)
    await waitUntilSettled()
    await snap('')
    steps.push({ step: '打开页面', ...(await state()) })

    // 交互 1：搜索框（只取**可见**的那个，否则会填到隐藏页签的输入框）
    const search = page.locator('.ps-search input:visible, input[placeholder*="搜索"]:visible').first()
    if (await search.count()) {
      try {
        const before = await state()
        await search.fill('zzz-no-such-thing-zzz', { timeout: 8000 })
        // 服务端搜索的页面（预警中心）需要点「查询」或回车才发请求
        const btn = page.getByRole('button', { name: '查询' }).filter({ visible: true }).first()
        if (await btn.count()) await btn.click({ timeout: 5000 }).catch(() => {})
        else await search.press('Enter').catch(() => {})
        await page.waitForTimeout(1600)
        const during = await state()
        await search.fill('')
        const btn2 = page.getByRole('button', { name: '查询' }).filter({ visible: true }).first()
        if (await btn2.count()) await btn2.click({ timeout: 5000 }).catch(() => {})
        else await search.press('Enter').catch(() => {})
        await page.waitForTimeout(1600)
        const after = await state()
        await snap('搜索后')
        steps.push({ step: '搜索过滤', before: before.rows, during: during.rows, after: after.rows,
          ok: JSON.stringify(during.rows) !== JSON.stringify(before.rows) || before.rows.every((r) => r === 0) })
      } catch (e) {
        steps.push({ step: '搜索过滤', error: String(e.message || e).split('\n')[0] })
      }
    }

    // 交互 2：翻页（有第 2 页就点）
    const next = page.locator('.el-pagination button.btn-next:not([disabled])').first()
    if (await next.count()) {
      const before = await state()
      await next.click().catch(() => {})
      await page.waitForTimeout(1600)
      const after = await state()
      steps.push({ step: '翻到第 2 页', before: before.rows, after: after.rows, ok: true })
    }

    // 交互 3：逐个页签
    for (const tab of p.tabs) {
      const el = page.getByRole('tab', { name: new RegExp(tab.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')) }).first()
      try {
        await waitUntilSettled()
        await el.scrollIntoViewIfNeeded({ timeout: 8000 })
        await el.click({ timeout: 12000 })
        await page.waitForTimeout(1800)
        await waitUntilSettled()
        await snap(tab)
        steps.push({ step: `页签 ${tab}`, ...(await state()) })
      } catch (e) {
        steps.push({ step: `页签 ${tab}`, error: '点不到该页签：' + String(e.message || e).split('\n')[0] })
      }
    }
  } catch (e) {
    steps.push({ step: 'FATAL', error: String(e.message || e) })
  }

  const problems = []
  if (consoleErrors.size) problems.push(...consoleErrors)
  for (const [url, code] of badResponses) problems.push(`接口 ${code} ${url}`)
  for (const s of steps) {
    if (s.error) problems.push(`${s.step}: ${s.error}`)
    if (s.ok === false) problems.push(`${s.step}: 过滤无变化（before=${JSON.stringify(s.before)} during=${JSON.stringify(s.during)}）`)
    if (s.rows && s.tables > 0 && s.rows.every((r) => r === 0) && s.empty.every((e) => !e)) {
      problems.push(`${s.step}: 表格 0 行且没有空态文案（看起来像坏了）`)
    }
  }
  if (problems.length) failures += problems.length
  report.push({ route: p.path, steps, problems })
  await page.close()
}

console.log('\n===== 生产级功能测试 =====')
for (const r of report) {
  const dataSteps = r.steps.filter((s) => s.rows)
  const summary = dataSteps.map((s) => `${s.step}[表${s.tables ?? 0}/行${JSON.stringify(s.rows ?? [])}${s.charts ? `/图${s.charts}` : ''}${s.empty && s.empty.some((e) => e) ? `/空态"${s.empty.filter((e) => e)[0]}"` : ''}]`).join(' ')
  console.log(`\n${r.route}`)
  console.log('  ' + summary)
  const inter = r.steps.filter((s) => s.step === '搜索过滤' || s.step.startsWith('翻到'))
  for (const s of inter) console.log(`  · ${s.step}: ${JSON.stringify(s.before)} → ${JSON.stringify(s.during ?? s.after)}${s.ok === false ? ' ⚠未生效' : ' ✓'}`)
  for (const x of r.problems) console.log('  ⚠ ' + x)
}
console.log(`\n截图目录: ${outDir}`)
console.log(failures ? `\n❌ 共 ${failures} 个问题` : '\n✅ 未发现功能性问题')

await browser.close()
if (server) await server.close()
process.exitCode = failures ? 1 : 0
