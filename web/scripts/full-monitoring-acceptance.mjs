/**
 * 全流程容量监控验收：
 *  - 真实 Edge 走完所有页面/页签并截图；
 *  - 容量证据下钻、进程异常现场、压测中心、探针、报告导出；
 *  - 持续采样 health/data-health/agents，记录延迟、异常与 spool 变化；
 *  - 输出 JSON、Markdown、CSV 和截图，便于复核。
 *
 * 用法：
 *   $env:UI_URL='http://192.0.2.3:5000'
 *   $env:STABILITY_MINUTES='10'
 *   node scripts/full-monitoring-acceptance.mjs
 */
import { chromium } from 'playwright'
import fs from 'node:fs'
import path from 'node:path'

const base = (process.env.UI_URL || 'http://192.0.2.3:5000').replace(/\/$/, '')
const stabilityMinutes = Math.max(1, Number(process.env.STABILITY_MINUTES || 10))
const sampleSeconds = Math.max(10, Number(process.env.STABILITY_SAMPLE_SECONDS || 20))
const skipBrowser = process.env.SKIP_BROWSER === '1'
const stamp = new Date().toISOString().replace(/[:.]/g, '-')
const root = path.resolve(import.meta.dirname, '..', '..')
const outDir = path.join(root, 'output', 'acceptance', stamp)
fs.mkdirSync(outDir, { recursive: true })

const headers = { 'X-User': 'acceptance-test', 'X-Role': 'SystemAdmin' }
const timings = []
const checks = []
const browserErrors = []
const apiFailures = []
let screenshotIndex = 0

async function timed(name, fn) {
  const started = Date.now()
  try {
    const value = await fn()
    timings.push({ name, ms: Date.now() - started, status: 'PASS' })
    return value
  } catch (error) {
    timings.push({ name, ms: Date.now() - started, status: 'FAIL', error: String(error?.message || error) })
    throw error
  }
}

function check(name, pass, detail = '') {
  checks.push({ name, pass: !!pass, detail })
}

async function api(pathname, options = {}) {
  const started = Date.now()
  const response = await fetch(base + pathname, {
    ...options,
    headers: { ...headers, ...(options.body ? { 'Content-Type': 'application/json' } : {}), ...(options.headers || {}) }
  })
  const elapsed = Date.now() - started
  const contentType = response.headers.get('content-type') || ''
  let body
  if (contentType.includes('application/json')) body = await response.json()
  else body = Buffer.from(await response.arrayBuffer())
  timings.push({ name: `API ${options.method || 'GET'} ${pathname}`, ms: elapsed, status: response.ok ? 'PASS' : 'FAIL', code: response.status })
  if (!response.ok) apiFailures.push({ path: pathname, code: response.status, body: Buffer.isBuffer(body) ? body.toString('utf8').slice(0, 500) : body })
  return { response, body, elapsed }
}

async function screenshot(page, name) {
  screenshotIndex++
  const file = path.join(outDir, `${String(screenshotIndex).padStart(3, '0')}-${name.replace(/[^\w\u4e00-\u9fa5-]+/g, '_')}.png`)
  await page.screenshot({ path: file, fullPage: true })
  return file
}

async function pageState(page) {
  return page.evaluate(() => {
    const visible = el => !!el && el.offsetParent !== null && el.getBoundingClientRect().height > 0
    const tables = [...document.querySelectorAll('.el-table')].filter(visible)
    return {
      tables: tables.length,
      rows: tables.map(t => t.querySelectorAll('.el-table__body tr.el-table__row').length),
      empty: tables.map(t => t.querySelector('.el-table__empty-text')?.innerText?.trim() || ''),
      charts: [...document.querySelectorAll('canvas')].filter(visible).length,
      stats: [...document.querySelectorAll('.ps-stat-value')].filter(visible).map(x => x.innerText.trim()),
      cards: [...document.querySelectorAll('.ps-card, .el-card')].filter(visible).length,
      contentTextLength: (document.querySelector('.el-main')?.innerText || '').trim().length
    }
  })
}

async function waitSettled(page, ms = 1200) {
  await page.waitForTimeout(ms)
  await page.waitForFunction(() => {
    const visible = el => !!el && el.offsetParent !== null && el.getBoundingClientRect().height > 0
    return ![...document.querySelectorAll('.el-loading-mask')].some(visible)
  }, null, { timeout: 25000 }).catch(() => {})
}

async function closeDrawer(page) {
  const close = page.locator('.el-drawer__close-btn:visible').first()
  if (await close.count()) await close.click().catch(() => {})
  await page.waitForTimeout(400)
}

async function openRoute(page, route) {
  const started = Date.now()
  await page.goto(`${base}/#${route.path}`, { waitUntil: 'domcontentloaded' })
  const domMs = Date.now() - started
  await waitSettled(page, 1800)
  const settledMs = Date.now() - started
  const state = await pageState(page)
  const shot = await screenshot(page, `${route.name}-open`)
  timings.push({ name: `页面 ${route.path}`, ms: settledMs, status: 'PASS', domMs, rows: state.rows })
  return { domMs, settledMs, state, shot }
}

const routeList = [
  { path: '/overview', name: 'overview', tabs: ['概览', '服务器健康', '容量风险', '慢请求'] },
  { path: '/sites', name: 'sites', tabs: [] },
  { path: '/iis', name: 'iis', tabs: ['Top 慢请求', '慢请求明细'] },
  { path: '/traffic', name: 'traffic', tabs: ['概览', '用户排行', '工具行为'] },
  { path: '/server-health', name: 'server-health', tabs: ['服务器性能', '性能趋势', '应用池与服务', '错误中心'] },
  { path: '/capacity', name: 'capacity', tabs: [] },
  { path: '/load-tests', name: 'load-tests', tabs: [] },
  { path: '/availability', name: 'availability', tabs: [] },
  { path: '/sql', name: 'sql', tabs: ['连接与阻塞', '等待与 I/O', 'Top SQL', '索引与可用性'] },
  { path: '/alerts', name: 'alerts', tabs: ['预警列表', '处理 SLA'] },
  { path: '/rules', name: 'rules', tabs: [] },
  { path: '/notification', name: 'notification', tabs: ['SMTP 服务器', '收件人', '发送记录'] },
  { path: '/agents', name: 'agents', tabs: ['Agent 列表', '日志采集进度'] },
  { path: '/reports', name: 'reports', tabs: ['日报', '周报', '月报', '容量月报/季报', '容量风险', '拆分建议报告'] },
  { path: '/user-audit', name: 'user-audit', tabs: ['概览', '访问热度', '操作明细'] },
  { path: '/restore', name: 'restore', tabs: [] },
  { path: '/archive', name: 'archive', tabs: [] },
  { path: '/preview/ARC-20260921-297c34815e', name: 'preview', tabs: [] }
]

async function runBrowserSuite() {
  const browser = await chromium.launch({ channel: 'msedge', headless: true })
  const context = await browser.newContext({ viewport: { width: 1600, height: 950 } })
  const page = await context.newPage()
  const consoleErrors = []
  const badResponses = []
  page.on('pageerror', e => consoleErrors.push(`PAGEERROR: ${e.message}`))
  page.on('console', msg => {
    if (msg.type() === 'error' && !/favicon|Failed to load resource/.test(msg.text())) consoleErrors.push(`CONSOLE: ${msg.text()}`)
  })
  page.on('response', r => {
    if (r.url().includes('/api/') && r.status() >= 400) badResponses.push({ url: r.url().replace(base, ''), status: r.status() })
  })

  try {
    // Resolve a real site for the detail route.
    const sites = await api('/api/dashboard/sites?page=1&pageSize=1')
    const realSiteId = sites.body?.items?.[0]?.id
    if (realSiteId) routeList.push({ path: `/sites/${realSiteId}`, name: 'site-detail', tabs: [] })

    for (const route of routeList) {
      const info = await openRoute(page, route)
      check(`页面可加载 ${route.path}`,
        info.state.tables > 0 || info.state.charts > 0 || info.state.stats.length > 0 ||
        info.state.cards > 0 || info.state.contentTextLength > 30,
        JSON.stringify(info.state))
      for (const tab of route.tabs) {
        try {
          await page.getByRole('tab', { name: new RegExp(tab.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')) }).first().click({ timeout: 10000 })
          await waitSettled(page, 900)
          await screenshot(page, `${route.name}-tab-${tab}`)
          checks.push({ name: `页签 ${route.path} / ${tab}`, pass: true, detail: '' })
        } catch (error) {
          checks.push({ name: `页签 ${route.path} / ${tab}`, pass: false, detail: String(error?.message || error) })
        }
      }
    }

    // 容量结论证据下钻
    await timed('流程：容量证据下钻', async () => {
      await openRoute(page, { path: '/capacity', name: 'capacity-flow', tabs: [] })
      const drill = page.getByRole('button', { name: '下钻' }).first()
      await drill.click({ timeout: 10000 })
      await page.waitForTimeout(1000)
      await screenshot(page, 'capacity-drilldown')
      check('容量证据抽屉', await page.locator('.el-drawer:visible').count() > 0)
      await closeDrawer(page)
    })

    // 进程异常现场
    await timed('流程：进程异常现场', async () => {
      await openRoute(page, { path: '/capacity', name: 'process-flow', tabs: [] })
      const title = page.getByText('进程异常现场', { exact: true }).first()
      await title.scrollIntoViewIfNeeded()
      await page.waitForTimeout(600)
      await screenshot(page, 'capacity-process-section')
      const detail = page.getByRole('button', { name: '现场', exact: true }).first()
      if (await detail.count()) {
        await detail.click()
        await page.waitForTimeout(700)
        await screenshot(page, 'capacity-process-detail')
        check('进程异常详情抽屉', await page.locator('.el-drawer:visible').count() > 0)
        await closeDrawer(page)
      } else {
        checks.push({ name: '进程异常详情抽屉', pass: false, detail: '当前窗口没有可点击的异常记录' })
      }
    })

    // 压测中心：页面 + 新建 + 复制 + 详情
    let tempRunId = null
    const tempName = `验收临时场景 ${stamp}`
    await timed('流程：压测中心', async () => {
      await openRoute(page, { path: '/load-tests', name: 'load-tests-flow', tabs: [] })
      await page.getByRole('button', { name: '新建场景' }).click()
      const dialog = page.getByRole('dialog')
      const field = label => dialog.locator('.el-form-item').filter({ hasText: label }).locator('input').first()
      await field('场景名称').fill(tempName)
      await field('目标并发').fill('10')
      await dialog.getByRole('button', { name: '保存' }).click()
      await page.waitForTimeout(1000)
      await screenshot(page, 'load-tests-created')
      const created = await api('/api/load-tests?take=200')
      tempRunId = created.body?.items?.find(x => x.name === tempName)?.id
      check('压测中心 UI 新建场景', !!tempRunId)
      if (tempRunId) {
        const row = page.locator('.el-table__row').filter({ hasText: tempName }).first()
        await row.getByRole('button', { name: '详情' }).click()
        await page.waitForTimeout(600)
        await screenshot(page, 'load-tests-detail')
        await closeDrawer(page)
        await row.getByRole('button', { name: '复制' }).click()
        await page.waitForTimeout(800)
        await screenshot(page, 'load-tests-copy')
      }
    })

    // 探针：立即探测 + 浏览器测量
    await timed('流程：可用性探针', async () => {
      await openRoute(page, { path: '/availability', name: 'availability-flow', tabs: [] })
      const run = page.getByRole('button', { name: '立即探测' }).first()
      await run.click()
      await page.waitForTimeout(2500)
      await screenshot(page, 'availability-server-probe')
      const browserProbe = page.getByRole('button', { name: '浏览器测量' }).first()
      await browserProbe.click()
      await page.waitForTimeout(4500)
      await screenshot(page, 'availability-browser-probe')
      const client = await api('/api/availability/client-timings?withinHours=1')
      check('真实浏览器延迟入库', (client.body?.items?.length || 0) > 0)
    })

    // 报告：生成 + 页面截图
    await timed('流程：容量报告', async () => {
      await page.goto(`${base}/#/reports`, { waitUntil: 'domcontentloaded' })
      await waitSettled(page, 1200)
      await page.getByRole('tab', { name: '容量月报/季报' }).click()
      await page.waitForTimeout(1500)
      const generate = page.getByRole('button', { name: '生成' }).first()
      if (await generate.count()) await generate.click()
      await waitSettled(page, 1500)
      await screenshot(page, 'reports-capacity-generated')
      check('容量报告页面显示结论', await page.getByText(/不可签发容量承诺|容量结论|筛查/).count() > 0)
    })

    await timed('流程：SQL 压力数据', async () => {
      await openRoute(page, { path: '/sql', name: 'sql-data-check', tabs: [] })
      const state = await pageState(page)
      check('SQL 压力页显示真实数据', state.rows.some(r => r > 0), JSON.stringify(state.rows))
    })

    if (tempRunId) {
      const list = await api('/api/load-tests?take=200')
      const copies = (list.body?.items || []).filter(x => x.name === `${tempName}（副本）`).map(x => x.id)
      for (const id of [tempRunId, ...copies]) await api(`/api/load-tests/${id}`, { method: 'DELETE' })
    }

    check('浏览器无页面/控制台异常', consoleErrors.length === 0, consoleErrors.join(' | '))
    check('浏览器无 API 4xx/5xx', badResponses.length === 0, JSON.stringify(badResponses))
    browserErrors.push(...consoleErrors)
    return { consoleErrors, badResponses }
  } finally {
    await browser.close()
  }
}

async function checkMonitoringApis() {
  const health = await api('/api/health/full')
  const dataHealth = await api('/api/capacity/data-health')
  const agents = await api('/api/agents')
  const rules = await api('/api/rules')
  // 异常现场不是每分钟都有。用 7 天窗口验证真实历史证据，并继续下钻首条明细；
  // 不能只看最近 6 小时，否则在系统运行正常时会把“无异常”误判成“功能失效”。
  const process = await api('/api/process-forensics?withinHours=168&take=10')
  const processItem = process.body?.items?.[0]
  const processDetail = processItem?.id
    ? await api(`/api/process-forensics/${processItem.id}`)
    : null
  const estimate = await api('/api/capacity/estimate?currentUsers=20000&additionalUsers=5000&targetMode=additional&userBasis=registered')
  const drillBucket = (await api('/api/capacity/latest')).body?.bucketStart
  if (drillBucket) await api(`/api/capacity/drilldown?bucketStart=${encodeURIComponent(drillBucket)}`)
  const impact = await api('/api/capacity/change-impact?withinHours=6')
  const sqlSamples = []
  for (let i = 0; i < 5; i++) {
    const result = await api('/api/sql/overview')
    sqlSamples.push(result.elapsed)
    await new Promise(resolve => setTimeout(resolve, 250))
  }
  const sqlWorstMs = Math.max(...sqlSamples)
  const topQueries = await api('/api/sql/top-queries?top=15')
  const loadTests = await api('/api/load-tests?take=200')
  const runId = loadTests.body?.items?.[0]?.id
  if (runId) {
    for (const format of ['md', 'pdf', 'xlsx']) {
      const result = await api(`/api/load-tests/${runId}/export?format=${format}`)
      fs.writeFileSync(path.join(outDir, `load-test-${runId}.${format}`), result.body)
    }
  }
  for (const format of ['md', 'pdf', 'xlsx']) {
    const result = await api(`/api/reports/capacity?period=month&currentUsers=20000&additionalUsers=5000&format=${format}`)
    fs.writeFileSync(path.join(outDir, `capacity-report.${format}`), result.body)
  }
  check('health/full = HEALTHY', health.body?.status === 'HEALTHY', JSON.stringify(health.body?.components))
  check('data-health 非降级', ['HEALTHY', 'IDLE'].includes(dataHealth.body?.status), JSON.stringify(dataHealth.body?.sources))
  // Archive Agent 不上报 spool，不能把 null 当成“积压/故障”。只检查有 spool 遥测的监控节点，
  // 并用生产告警阈值（5 批 / 5 MiB）判断；短时补传由稳定性采样确认会归零。
  const spoolAgents = (agents.body?.items || []).filter(x => x.spoolBatchCount != null)
  check('监控节点 spool 未达告警阈值',
    spoolAgents.length > 0 && spoolAgents.every(x =>
      (x.spoolBatchCount ?? 0) < 5 && (x.spoolBytes ?? 0) < 5 * 1024 * 1024),
    JSON.stringify(spoolAgents.map(x => [x.serverName, x.spoolBatchCount, x.spoolBytes])))
  check('容量告警规则已启用', (rules.body?.items || []).filter(x => ['PROCESS_CPU_HIGH', 'SQL_CPU_HIGH', 'REQUESTS_REJECTED', 'WFE_DISK_LATENCY', 'NIC_UTILIZATION'].includes(x.ruleCode)).every(x => x.enabled), '')
  check('进程异常现场及明细可查询',
    Array.isArray(process.body?.items) && processItem != null &&
      processDetail?.body?.id === processItem.id &&
      !!processDetail?.body?.processesJson,
    JSON.stringify(processItem))
  check('容量估算保持样本门禁', estimate.body?.status === 'UNKNOWN', `status=${estimate.body?.status}, reason=${estimate.body?.reason}`)
  check('变更关联可查询', Array.isArray(impact.body?.anomalies), '')
  check('SQL 总览连续查询均低于 3 秒', sqlWorstMs < 3000, JSON.stringify(sqlSamples))
  const rawTopQueryTime = topQueries.body?.collectTime || ''
  const topQueryIso = /(?:Z|[+-]\d{2}:\d{2})$/i.test(rawTopQueryTime) ? rawTopQueryTime : `${rawTopQueryTime}Z`
  const topQueryTime = rawTopQueryTime ? new Date(topQueryIso).getTime() : NaN
  check('Top SQL 数据在 2 小时内', Number.isFinite(topQueryTime) && Date.now() - topQueryTime <= 2 * 60 * 60 * 1000,
    `collectTime=${topQueries.body?.collectTime}, items=${topQueries.body?.items?.length || 0}`)
  return { health: health.body, dataHealth: dataHealth.body, agents: agents.body, rules: rules.body, process: process.body, estimate: estimate.body, impact: impact.body }
}

async function stabilityRun() {
  const samples = []
  const total = stabilityMinutes * 60
  for (let elapsed = 0; elapsed <= total; elapsed += sampleSeconds) {
    const started = Date.now()
    try {
      const [health, dataHealth, agents] = await Promise.all([
        api('/api/health/full'), api('/api/capacity/data-health'), api('/api/agents')
      ])
      samples.push({
        at: new Date().toISOString(),
        elapsedSeconds: elapsed,
        latencyMs: Date.now() - started,
        health: health.body?.status,
        dataHealth: dataHealth.body?.status,
        spool: (agents.body?.items || []).map(x => x.spoolBatchCount || 0),
        heartbeat: (agents.body?.items || []).map(x => x.lastHeartbeat || null)
      })
    } catch (error) {
      samples.push({ at: new Date().toISOString(), elapsedSeconds: elapsed, latencyMs: Date.now() - started, error: String(error?.message || error) })
    }
    if (elapsed < total) await new Promise(r => setTimeout(r, sampleSeconds * 1000))
  }
  check('稳定性采样无失败', samples.every(x => !x.error), samples.filter(x => x.error).map(x => x.error).join(' | '))
  check('稳定性采样 health 持续 HEALTHY', samples.every(x => x.health === 'HEALTHY'), '')
  check('稳定性采样 data-health 持续 HEALTHY/IDLE', samples.every(x => ['HEALTHY', 'IDLE'].includes(x.dataHealth)), '')
  const spools = samples.map(x => x.spool || [])
  const maxSpool = Math.max(0, ...spools.flat())
  let maxConsecutive = 0, currentConsecutive = 0
  for (const row of spools) {
    const hasSpool = row.some(v => v > 0)
    currentConsecutive = hasSpool ? currentConsecutive + 1 : 0
    maxConsecutive = Math.max(maxConsecutive, currentConsecutive)
  }
  // A single durable batch may stay visible while the SQL writer is committing.
  // Less than 2 minutes is a transient queue, not a sustained backlog.
  check('稳定性采样无持续 spool 积压', maxSpool <= 5 && maxConsecutive <= 6,
    `maxSpool=${maxSpool}, maxConsecutiveSamples=${maxConsecutive}`)
  return samples
}

function renderMarkdown(result) {
  const passed = checks.filter(x => x.pass).length
  const totalTiming = timings.reduce((sum, x) => sum + x.ms, 0)
  const stability = result.stability || []
  const latencies = stability.map(x => x.latencyMs).filter(x => Number.isFinite(x)).sort((a, b) => a - b)
  const p95 = latencies.length ? latencies[Math.ceil(latencies.length * 0.95) - 1] : null
  const lines = [
    '# 容量监控全流程验收报告', '',
    `- 时间：${new Date().toISOString()}`,
    `- 目标：${base}`,
    `- 结果：${passed}/${checks.length} 检查通过`,
    `- 浏览器/页面耗时合计：${totalTiming} ms`,
    `- 稳定性采样：${stabilityMinutes} 分钟，${stability.length} 次；API 延迟 P95=${p95 ?? '—'} ms`,
    '', '## 检查项', '',
    '| 检查 | 结果 | 说明 |', '|---|---|---|',
    ...checks.map(x => `| ${x.name.replace(/\|/g, '\\|')} | ${x.pass ? 'PASS' : 'FAIL'} | ${String(x.detail || '').replace(/\|/g, '\\|').slice(0, 240)} |`),
    '', '## 稳定性', '',
    `- 采样间隔：${sampleSeconds} 秒`,
    `- 最大 API 延迟：${latencies.length ? Math.max(...latencies) : '—'} ms`,
    `- spool 序列：${stability.length ? JSON.stringify(stability.map(x => x.spool)) : '—'}`,
    '', '## 产物', '',
    `- 截图目录：\`${outDir}\``,
    '- JSON：`acceptance-report.json`',
    '- 耗时：`timings.csv`',
    '- 稳定性原始：`stability.json`',
    '', '> 容量估算通过历史筛查不等于承载承诺；本次仍以 UNKNOWN 门禁结果为准。'
  ]
  return lines.join('\n')
}

let result
try {
  result = {
    startedAt: new Date().toISOString(), base,
    browser: skipBrowser ? { skipped: true, reason: 'SKIP_BROWSER=1' } : await runBrowserSuite()
  }
  result.monitoring = await checkMonitoringApis()
  result.stability = await stabilityRun()
  result.checks = checks
  result.timings = timings
  result.browserErrors = browserErrors
  result.apiFailures = apiFailures
  result.finishedAt = new Date().toISOString()
  fs.writeFileSync(path.join(outDir, 'acceptance-report.json'), JSON.stringify(result, null, 2))
  fs.writeFileSync(path.join(outDir, 'timings.csv'), 'name,ms,status,code,domMs,rows\n' +
    timings.map(x => [x.name, x.ms, x.status, x.code || '', x.domMs || '', x.rows ? JSON.stringify(x.rows) : '']
      .map(v => `"${String(v).replaceAll('"', '""')}"`).join(',')).join('\n'))
  fs.writeFileSync(path.join(outDir, 'stability.json'), JSON.stringify(result.stability, null, 2))
  const failed = checks.filter(x => !x.pass)
  fs.writeFileSync(path.join(outDir, 'acceptance-report.md'), renderMarkdown(result))
  console.log(JSON.stringify({
    outDir,
    checks: `${checks.length - failed.length}/${checks.length}`,
    failures: failed,
    totalTimingMs: timings.reduce((sum, x) => sum + x.ms, 0),
    stabilitySamples: result.stability.length,
    apiFailures: apiFailures.length,
    browserErrors: browserErrors.length
  }, null, 2))
  if (failed.length) process.exitCode = 1
} catch (error) {
  result = { startedAt: new Date().toISOString(), base, error: String(error?.stack || error), checks, timings }
  fs.writeFileSync(path.join(outDir, 'acceptance-report.json'), JSON.stringify(result, null, 2))
  fs.writeFileSync(path.join(outDir, 'acceptance-report.md'), renderMarkdown(result))
  console.error(error)
  process.exitCode = 1
}
