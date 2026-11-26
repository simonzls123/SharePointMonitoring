// 截"归档任务监控"整卡片（含 扫描进度 + 扫描历史），用于验证"扫描进度和历史"可查看。
// 用法：SHOT_BASE/SHOT_TAG
const puppeteer = require('puppeteer');
const path = require('path');
const fs = require('fs');
const base = (process.env.SHOT_BASE || 'http://192.0.2.3:5000').replace(/\/$/, '');
const tag = process.env.SHOT_TAG || 'hist';
const outDir = path.resolve(process.env.SHOT_OUT || path.join(__dirname, '..', '..', 'output', 'playwright', 'e2e'));
fs.mkdirSync(outDir, { recursive: true });
const sleep = ms => new Promise(r => setTimeout(r, ms));

(async () => {
  const edge = process.env.SHOT_BROWSER || 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe';
  const opts = { headless: 'new', args: ['--no-sandbox', '--disable-gpu', '--hide-scrollbars'] };
  if (fs.existsSync(edge)) opts.executablePath = edge;
  const browser = await puppeteer.launch(opts);
  const page = await browser.newPage();
  await page.setViewport({ width: 1700, height: 1000, deviceScaleFactor: 1.3 });
  await page.goto(base + '/', { waitUntil: 'domcontentloaded' });
  await page.evaluate(() => {
    localStorage.setItem('spm.role', 'SystemAdmin');
    localStorage.setItem('spm.actor', 'CONTOSO\\svc-monitoring');
  });
  await page.goto(base + '/#/archive', { waitUntil: 'domcontentloaded' });
  await page.reload({ waitUntil: 'domcontentloaded' });
  await sleep(9000);   // 等监控 + 扫描历史两轮加载
  const idx = await page.evaluate(() => {
    const cards = Array.from(document.querySelectorAll('.el-card'));
    return cards.findIndex(c => (c.textContent || '').includes('归档任务监控'));
  });
  if (idx < 0) { console.log('MISS monitor card'); await browser.close(); return; }
  const cards = await page.$$('.el-card');
  await page.evaluate(el => el.scrollIntoView({ block: 'start' }), cards[idx]);
  await sleep(800);
  const file = path.join(outDir, `${tag}-归档任务监控-扫描进度与历史.png`);
  await cards[idx].screenshot({ path: file });
  console.log('saved', file);
  await browser.close();
})().catch(e => { console.error('SHOT FAILED:', e.message); process.exit(1); });
