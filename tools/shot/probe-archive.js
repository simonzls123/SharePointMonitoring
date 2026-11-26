// Probe /archive page: dump console errors + visible button labels + failed network requests
const puppeteer = require('puppeteer');
const base = (process.argv[2] || 'http://localhost:5173').replace(/\/$/, '');
const sleep = ms => new Promise(r => setTimeout(r, ms));
(async () => {
  const browser = await puppeteer.launch({ headless: 'new', args: ['--no-sandbox'] });
  const page = await browser.newPage();
  await page.setViewport({ width: 1700, height: 950 });
  const errs = [], neterr = [];
  page.on('console', m => { if (m.type() === 'error') errs.push(m.text().slice(0, 200)); });
  page.on('pageerror', e => errs.push('PAGEERROR ' + e.message.slice(0, 200)));
  page.on('requestfailed', r => neterr.push(r.url() + ' :: ' + (r.failure() && r.failure().errorText)));
  page.on('response', r => { if (r.status() >= 400) neterr.push('HTTP ' + r.status() + ' ' + r.url()); });
  await page.goto(base + '/#/archive', { waitUntil: 'networkidle2', timeout: 30000 }).catch(e => errs.push('GOTO ' + e.message));
  await sleep(4000);
  const btns = await page.evaluate(() => [...document.querySelectorAll('button,.el-button')].filter(b => b.offsetParent !== null).map(b => b.textContent.replace(/\s+/g, '')).filter(Boolean));
  console.log('=== BUTTONS (' + btns.length + ') ===');
  console.log(btns.join(' | '));
  console.log('=== CONSOLE ERRORS (' + errs.length + ') ===');
  errs.slice(0, 15).forEach(e => console.log(e));
  console.log('=== NETWORK FAIL/4xx/5xx (' + neterr.length + ') ===');
  neterr.slice(0, 15).forEach(e => console.log(e));
  await browser.close();
})().catch(e => { console.error('FATAL', e.message); process.exit(1); });
