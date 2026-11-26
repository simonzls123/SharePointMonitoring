import { chromium } from 'playwright'
import fs from 'node:fs'
import path from 'node:path'

const base = (process.env.UI_URL || 'http://192.0.2.3:5000').replace(/\/$/, '')
const outDir = path.resolve(import.meta.dirname, '..', '..', 'output', 'playwright', 'sop-images')
fs.mkdirSync(outDir, { recursive: true })

const browser = await chromium.launch({ channel: 'msedge', headless: true })
const context = await browser.newContext({ viewport: { width: 1600, height: 1000 }, deviceScaleFactor: 1 })
const page = await context.newPage()
const captured = []

const replacements = [
  ['WIN-0HCOS5TO4J1', 'WFE-01'],
  ['WIN-BTK47LMFDFJ', 'WFE-02'],
  ['DP-AGENT-1', 'FARM-COLLECT-01'],
  ['DP-AGENT-2', 'FARM-COLLECT-02'],
  ['SQL01', 'SQL-MON01'],
  ['192.0.2.4', 'dms.example.internal'],
  ['192.0.2.3', 'monitor.example.internal'],
  ['192.0.2.6', 'monitoring-sql.example.internal'],
  ['domain\\sp.admin', 'DOMAIN\\operator']
]

async function settle(ms = 1800) {
  await page.waitForTimeout(ms)
  await page.waitForFunction(() => {
    const visible = el => !!el && el.offsetParent !== null && el.getBoundingClientRect().height > 0
    return ![...document.querySelectorAll('.el-loading-mask')].some(visible)
  }, null, { timeout: 25000 }).catch(() => {})
}

async function anonymize() {
  await page.evaluate(map => {
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT)
    let node
    while ((node = walker.nextNode())) {
      let text = node.nodeValue || ''
      for (const [from, to] of map) text = text.split(from).join(to)
      if (text !== node.nodeValue) node.nodeValue = text
    }
    for (const el of document.querySelectorAll('input, textarea')) {
      let value = el.value || ''
      for (const [from, to] of map) value = value.split(from).join(to)
      if (value !== el.value) el.value = value
      let placeholder = el.getAttribute('placeholder') || ''
      for (const [from, to] of map) placeholder = placeholder.split(from).join(to)
      if (placeholder !== (el.getAttribute('placeholder') || '')) el.setAttribute('placeholder', placeholder)
    }
  }, replacements)
}

async function clearOverlay() {
  await page.evaluate(() => document.querySelectorAll('[data-sop-overlay]').forEach(el => el.remove()))
}

async function annotate(marks, banner = '示意界面：生产环境会显示你的服务器名称') {
  const boxes = []
  for (const mark of marks) {
    try {
      const locator = mark.locator.first()
      if (!(await locator.count())) continue
      const box = await locator.boundingBox()
      if (box && box.width > 2 && box.height > 2) boxes.push({ n: mark.n, label: mark.label, box })
    } catch { }
  }
  await page.evaluate(({ boxes, banner }) => {
    const add = (style, text, className) => {
      const el = document.createElement('div')
      el.dataset.sopOverlay = '1'
      if (className) el.className = className
      Object.assign(el.style, style)
      el.textContent = text
      document.body.appendChild(el)
      return el
    }
    const bannerEl = add({
      position: 'fixed', left: '50%', bottom: '12px', transform: 'translateX(-50%)',
      zIndex: '2147483647', background: 'rgba(17,24,39,.94)', color: '#fff',
      padding: '8px 16px', borderRadius: '18px', font: '600 14px Microsoft YaHei, sans-serif',
      boxShadow: '0 4px 16px rgba(0,0,0,.3)', pointerEvents: 'none'
    }, banner)
    bannerEl.dataset.sopOverlay = '1'
    for (const item of boxes) {
      const { x, y, width, height } = item.box
      add({
        position: 'fixed', left: `${Math.max(0, x - 3)}px`, top: `${Math.max(0, y - 3)}px`,
        width: `${Math.max(8, Math.min(width + 6, innerWidth - Math.max(0, x - 3) - 4))}px`,
        height: `${Math.max(8, Math.min(height + 6, innerHeight - Math.max(0, y - 3) - 4))}px`,
        border: '3px solid #e11d48', borderRadius: '6px', background: 'rgba(225,29,72,.055)',
        zIndex: '2147483646', pointerEvents: 'none'
      }, '')
      add({
        position: 'fixed', left: `${Math.max(4, x + 6)}px`, top: `${Math.max(4, y + 6)}px`,
        zIndex: '2147483647', background: '#e11d48', color: '#fff', minWidth: '24px',
        height: '24px', lineHeight: '24px', textAlign: 'center', borderRadius: '12px',
        font: '700 13px Arial, sans-serif', pointerEvents: 'none'
      }, String(item.n))
      if (item.label) {
        add({
          position: 'fixed', left: `${Math.max(4, x + 36)}px`, top: `${Math.max(4, y + 6)}px`,
          zIndex: '2147483647', background: 'rgba(255,255,255,.96)', color: '#9f1239',
          padding: '2px 8px', height: '24px', lineHeight: '20px', borderRadius: '12px',
          border: '1px solid #fecdd3', font: '600 12px Microsoft YaHei, sans-serif',
          whiteSpace: 'nowrap', pointerEvents: 'none'
        }, item.label)
      }
    }
  }, { boxes, banner })
  await page.waitForTimeout(150)
}

async function screenshot(name, marks, banner) {
  await anonymize()
  await clearOverlay()
  await annotate(marks, banner)
  const file = path.join(outDir, name)
  await page.screenshot({ path: file })
  captured.push({ file, name, marks: marks.map(x => x.label || String(x.n)) })
  await clearOverlay()
}

async function goto(route, waitMs = 1800) {
  await page.goto(`${base}/#${route}`, { waitUntil: 'domcontentloaded' })
  await settle(waitMs)
}

const L = selector => ({ locator: page.locator(selector).filter({ visible: true }) })
const T = text => ({ locator: page.getByText(text, { exact: false }).filter({ visible: true }) })
const B = name => ({ locator: page.getByRole('button', { name }).filter({ visible: true }) })

try {
  await goto('/overview', 2200)
  await page.evaluate(() => scrollTo(0, 0))
  await screenshot('01-daily-overview.png', [
    { n: 1, label: '先看四项总数', locator: page.locator('.ps-stat-grid:visible').first() },
    { n: 2, label: '按页签继续下钻', locator: page.locator('.el-tabs:visible').first() },
    { n: 3, label: '运维总览入口', locator: page.getByText('运维总览', { exact: true }).first() }
  ])

  await goto('/agents')
  await screenshot('02-agent-list.png', [
    { n: 1, label: '每台服务器一行', locator: page.locator('.el-table:visible').first() },
    { n: 2, label: '状态看心跳', locator: page.locator('.el-table__body tr:visible').first() },
    { n: 3, label: '积压看这里', locator: page.getByRole('tab', { name: /日志采集进度/ }).first() }
  ])
  await page.getByRole('tab', { name: /日志采集进度/ }).first().click()
  await settle(900)
  await screenshot('03-agent-spool.png', [
    { n: 1, label: '进度状态', locator: page.getByText('进度', { exact: true }).first() },
    { n: 2, label: '未读与游标延迟', locator: page.getByText('IIS 未读 / 延迟', { exact: true }).first() },
    { n: 3, label: 'spool 必须是 0', locator: page.getByText('待补传 spool', { exact: true }).first() }
  ])

  await goto('/capacity', 2500)
  await page.evaluate(() => scrollTo(0, 0))
  await screenshot('04-capacity-filters.png', [
    { n: 1, label: '时间', locator: page.getByText('近 24 小时', { exact: true }).first() },
    { n: 2, label: '节点', locator: page.getByText('全部节点', { exact: true }).first() },
    { n: 3, label: '人数', locator: page.locator('.el-input-number:visible').first() },
    { n: 4, label: '口径', locator: page.getByText('注册用户口径', { exact: true }).first() },
    { n: 5, label: '健康', locator: page.locator('.el-alert:visible').filter({ hasText: '采集健康' }).first() }
  ])

  const capacityCard = page.locator('.ps-card:visible').filter({ hasText: '容量筛查' }).first()
  await capacityCard.scrollIntoViewIfNeeded()
  await settle(500)
  await screenshot('05-capacity-verdict.png', [
    { n: 1, label: '新增', locator: capacityCard.locator('th').filter({ hasText: '新增目标' }).first() },
    { n: 2, label: '并发/RPS', locator: capacityCard.locator('th').filter({ hasText: '目标峰值并发' }).first() },
    { n: 3, label: '限制层', locator: capacityCard.locator('th').filter({ hasText: '限制层' }).first() },
    { n: 4, label: '状态', locator: capacityCard.locator('th').filter({ hasText: '状态' }).first() },
    { n: 5, label: '原因', locator: capacityCard.locator('.capacity-reasons').first() }
  ])

  const wfeCard = page.locator('.ps-card:visible').filter({ hasText: '小时 WFE 资源' }).first()
  await wfeCard.scrollIntoViewIfNeeded()
  await settle(500)
  await screenshot('06-wfe-resources.png', [
    { n: 1, label: 'CPU 60%', locator: wfeCard.locator('th').filter({ hasText: 'CPU P95' }).first() },
    { n: 2, label: '队列', locator: wfeCard.locator('th').filter({ hasText: '队列 P95' }).first() },
    { n: 3, label: '内存 20%', locator: wfeCard.locator('th').filter({ hasText: '可用内存' }).first() },
    { n: 4, label: '等待 1000ms', locator: wfeCard.locator('th').filter({ hasText: '等待 P95' }).first() }
  ])

  const sqlCard = page.locator('.ps-card:visible').filter({ hasText: 'SQL 实例压力' }).first()
  await sqlCard.scrollIntoViewIfNeeded()
  await settle(500)
  await screenshot('07-sql-resources.png', [
    { n: 1, label: 'SQL CPU 70%', locator: sqlCard.locator('th').filter({ hasText: 'CPU P95' }).first() },
    { n: 2, label: '吞吐', locator: sqlCard.locator('th').filter({ hasText: 'Batch/s 平均' }).first() },
    { n: 3, label: 'PLE', locator: sqlCard.locator('th').filter({ hasText: 'PLE 最小秒' }).first() },
    { n: 4, label: '锁等待', locator: sqlCard.locator('th').filter({ hasText: '锁等待 P95' }).first() }
  ])

  const procCard = page.locator('.ps-card:visible').filter({ hasText: '进程异常现场' }).first()
  await procCard.scrollIntoViewIfNeeded()
  await settle(500)
  await screenshot('08-process-list.png', [
    { n: 1, label: '时间', locator: procCard.locator('th').filter({ hasText: '时间' }).first() },
    { n: 2, label: '主机 CPU', locator: procCard.locator('th').filter({ hasText: '主机 CPU' }).first() },
    { n: 3, label: '主进程', locator: procCard.locator('th').filter({ hasText: '主进程' }).first() },
    { n: 4, label: '点现场', locator: procCard.getByRole('button', { name: '现场' }).first() }
  ])
  const processButton = procCard.getByRole('button', { name: '现场' }).first()
  if (await processButton.count()) {
    await processButton.click()
    await settle(600)
    const drawer = page.locator('.el-drawer:visible').last()
    await screenshot('09-process-detail.png', [
      { n: 1, label: '触发原因', locator: drawer.getByText('触发原因', { exact: true }).first() },
      { n: 2, label: '进程 PID 和路径', locator: drawer.locator('.el-descriptions:visible').first() },
      { n: 3, label: 'Top 进程', locator: drawer.getByText('Top 进程', { exact: true }).first() },
      { n: 4, label: 'Dump 默认关闭', locator: drawer.getByText('Dump', { exact: true }).first() }
    ])
    await page.locator('.el-drawer__close-btn:visible').last().click().catch(() => {})
  }

  await goto('/load-tests')
  await screenshot('10-load-test-list.png', [
    { n: 1, label: '新建', locator: page.getByRole('button', { name: '新建场景' }).first() },
    { n: 2, label: '状态', locator: page.getByText('状态', { exact: true }).first() },
    { n: 3, label: '限制层', locator: page.getByText('限制层', { exact: true }).first() },
    { n: 4, label: '详情/导出', locator: page.getByText('详情', { exact: true }).first() }
  ])
  await page.getByRole('button', { name: '新建场景' }).click()
  await page.waitForTimeout(400)
  const dialog = page.getByRole('dialog').filter({ visible: true }).first()
  await screenshot('11-load-test-form.png', [
    { n: 1, label: '场景名称', locator: dialog.getByText('场景名称', { exact: true }).first() },
    { n: 2, label: '真实入口 URL', locator: dialog.getByText('目标 URL', { exact: true }).first() },
    { n: 3, label: '准备证明的人数', locator: dialog.getByText('目标并发', { exact: true }).first() },
    { n: 4, label: '真实站点和内容库', locator: dialog.getByText('内容库', { exact: true }).first() },
    { n: 5, label: '请求组合与读写比例', locator: dialog.getByText('场景 JSON', { exact: true }).first() }
  ])
  await dialog.getByRole('button', { name: '取消' }).click().catch(() => {})

  await goto('/availability')
  await screenshot('12-availability.png', [
    { n: 1, label: '探针目标', locator: page.getByText('探针目标', { exact: true }).first() },
    { n: 2, label: '状态、间隔和操作', locator: page.locator('.el-table:visible').first() },
    { n: 3, label: '成功率', locator: page.getByText('成功率', { exact: true }).first() },
    { n: 4, label: '真实浏览器体验', locator: page.getByText('真实浏览器延迟', { exact: true }).first() }
  ])
  const editProbe = page.getByRole('button', { name: '编辑' }).filter({ visible: true }).first()
  if (await editProbe.count()) {
    await editProbe.click()
    await settle(400)
    const probeDialog = page.getByRole('dialog').filter({ visible: true }).first()
    await screenshot('12b-availability-form.png', [
      { n: 1, label: '名称', locator: probeDialog.getByText('名称', { exact: true }).first() },
      { n: 2, label: '稳定 URL', locator: probeDialog.getByText('URL', { exact: true }).first() },
      { n: 3, label: '成功状态范围', locator: probeDialog.getByText('期望状态', { exact: true }).first() },
      { n: 4, label: '超时秒', locator: probeDialog.getByText('超时秒', { exact: true }).first() },
      { n: 5, label: '间隔分钟', locator: probeDialog.getByText('间隔分钟', { exact: true }).first() }
    ])
    await probeDialog.getByRole('button', { name: '取消' }).click().catch(() => {})
  }

  await goto('/alerts')
  await screenshot('13-alerts.png', [
    { n: 1, label: '先筛红黄和状态', locator: page.locator('.ps-toolbar:visible').first() },
    { n: 2, label: '对象和当前值', locator: page.getByText('当前值', { exact: true }).first() },
    { n: 3, label: '阈值', locator: page.getByText('阈值', { exact: true }).first() },
    { n: 4, label: '确认不等于解决', locator: page.getByRole('button', { name: '确认' }).first() }
  ])

  await goto('/reports')
  await page.getByRole('tab', { name: '容量月报/季报' }).click()
  await settle(1200)
  await screenshot('14-capacity-report.png', [
    { n: 1, label: '月报或季报', locator: page.getByText('容量月报/季报', { exact: true }).first() },
    { n: 2, label: '当前人数与新增目标', locator: page.locator('.el-input-number:visible').first() },
    { n: 3, label: '生成前确认口径', locator: page.getByRole('button', { name: '生成' }).first() },
    { n: 4, label: '导出留档', locator: page.getByRole('button', { name: '导出' }).first() }
  ])

  fs.writeFileSync(path.join(outDir, 'index.json'), JSON.stringify({
    base,
    generatedAt: new Date().toISOString(),
    images: captured
  }, null, 2))
  console.log(JSON.stringify({ outDir, images: captured.length }, null, 2))
} finally {
  await browser.close()
}
