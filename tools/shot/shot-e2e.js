// 生产级真机 E2E 演练的"关键点截图"脚本（puppeteer + 系统 Edge）。
//
// 设计取舍：归档页有几百行表格，整页 fullPage 会得到 4 万像素高的不可读长图；且页面是
// el-container(100vh)+el-main(overflow:auto) 固定布局。因此：
//   · 卡片类（策略 / 任务监控 / 访问采集 / 打开观测）→ 按 .el-card 元素截图（清晰、可读）；
//   · 整页类（用户操作审计 / 还原门户 / 预警中心）→ 视口截图（1700×1000）。
//
// 用法（参数也可用环境变量 SHOT_BASE / SHOT_TAG / SHOT_PHASE）：
//   node shot-e2e.js --tag r11 --phase start|running|done|restore
const puppeteer = require('puppeteer');
const path = require('path');
const fs = require('fs');

function argOf(name, def) {
  const i = process.argv.indexOf('--' + name);
  return i >= 0 && process.argv[i + 1] ? process.argv[i + 1] : def;
}
const base = argOf('base', process.env.SHOT_BASE || 'http://192.0.2.3:5000').replace(/\/$/, '');
const tag = argOf('tag', process.env.SHOT_TAG || 'shot');
const phase = argOf('phase', process.env.SHOT_PHASE || 'all');
const outDir = path.resolve(argOf('out', process.env.SHOT_OUT || path.join(__dirname, '..', '..', 'output', 'playwright', 'e2e')));
fs.mkdirSync(outDir, { recursive: true });
const sleep = ms => new Promise(r => setTimeout(r, ms));
const safeName = s => s.replace(/[\\/:*?"<>|]/g, '-');

async function openRoute(page, hash, waitMs) {
  await page.goto(base + '/#' + hash, { waitUntil: 'domcontentloaded' });
  await page.reload({ waitUntil: 'domcontentloaded' });   // 只改 hash 不重载，必须 reload 才进目标路由
  await sleep(waitMs);
}
async function shotCard(page, matchText, name) {
  const idx = await page.evaluate((t) => {
    const cards = Array.from(document.querySelectorAll('.el-card'));
    return cards.findIndex(c => (c.textContent || '').includes(t));
  }, matchText);
  if (idx < 0) { console.log('MISS card:', matchText); return null; }
  const cards = await page.$$('.el-card');
  const file = path.join(outDir, `${tag}-${safeName(name)}.png`);
  // 滚到卡片顶部，再按"视口裁切"截前 1200px：超长卡片（策略表/监控矩阵）元素整图会带大片空白且不可读
  await page.evaluate(el => el.scrollIntoView({ block: 'start', inline: 'nearest' }), cards[idx]);
  await sleep(600);
  const box = await cards[idx].boundingBox();
  const vp = page.viewport();
  if (box) {
    const clip = {
      x: Math.max(0, Math.round(box.x)),
      y: Math.max(0, Math.round(box.y)),
      width: Math.min(Math.round(box.width), vp.width),
      height: Math.min(Math.round(box.height), 1200),
    };
    await page.screenshot({ path: file, clip });
  } else {
    await cards[idx].screenshot({ path: file });
  }
  console.log('saved', file);
  return file;
}
async function shotViewport(page, name) {
  const file = path.join(outDir, `${tag}-${safeName(name)}.png`);
  await page.evaluate(() => { window.scrollTo(0, 0); const m = document.querySelector('.el-main'); if (m) m.scrollTop = 0; });
  await sleep(500);
  await page.screenshot({ path: file });
  console.log('saved', file);
  return file;
}

(async () => {
  const edge = process.env.SHOT_BROWSER || 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe';
  const opts = { headless: 'new', args: ['--no-sandbox', '--disable-gpu', '--disable-dev-shm-usage', '--hide-scrollbars'] };
  if (fs.existsSync(edge)) opts.executablePath = edge;
  const browser = await puppeteer.launch(opts);
  const page = await browser.newPage();
  await page.setViewport({ width: 1700, height: 1000, deviceScaleFactor: 1.4 });
  await page.goto(base + '/', { waitUntil: 'domcontentloaded' });
  await page.evaluate(() => {
    localStorage.setItem('spm.role', 'SystemAdmin');
    localStorage.setItem('spm.actor', 'CONTOSO\\svc-monitoring');
  });

  const plans = {
    start: [
      ['card', '归档策略', '01-策略列表（含命中/已归档/失败统计）'],
      ['card', '归档任务监控', '02-任务监控（Agent 心跳/槽位/进度）'],
    ],
    running: [
      ['card', '归档任务监控', '03-归档进行中（任务监控）'],
      ['card', '归档策略', '04-策略统计（进行中）'],
    ],
    done: [
      ['card', '归档策略', '05-策略统计（已归档）'],
      ['card', '归档打开观测', '06-打开观测（只读打开/写拒绝统计）'],
      ['card', '访问采集组件', '07-访问采集健康度'],
      ['page', '/user-audit', '08-用户操作审计'],
      ['page', '/alerts', '09-预警中心（归档告警）'],
    ],
    restore: [
      ['page', '/restore', '10-还原门户'],
      ['card', '归档策略', '11-还原后（策略统计）'],
    ],
    all: [
      ['card', '归档策略', '01-策略列表'],
      ['card', '归档任务监控', '02-任务监控'],
      ['card', '归档打开观测', '06-打开观测'],
      ['page', '/user-audit', '08-用户操作审计'],
    ],
  };
  const plan = plans[phase] || plans.all;
  for (const [kind, a, b] of plan) {
    if (kind === 'card') {
      await openRoute(page, '/archive', 4500);
      await shotCard(page, a, b);
    } else {
      await openRoute(page, a, 4000);
      await shotViewport(page, b);
    }
  }
  await browser.close();
})().catch(e => { console.error('SHOT FAILED:', e.message); process.exit(1); });
