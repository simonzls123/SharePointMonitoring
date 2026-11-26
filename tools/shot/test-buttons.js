// 真实(dev)环境逐按钮交互测试：驱动点击、处理确认框/表单/提示，每步截图到 docs/images/tests/。
// 重点：归档/还原全生命周期。用法: node test-buttons.js http://localhost:5180
const puppeteer = require('puppeteer');
const path = require('path');
const fs = require('fs');

const base = (process.argv[2] || 'http://localhost:5180').replace(/\/$/, '');
const outDir = path.resolve(__dirname, '..', '..', 'docs', 'images', 'tests');
fs.mkdirSync(outDir, { recursive: true });
const sleep = ms => new Promise(r => setTimeout(r, ms));

let seq = 0;
const report = [];
function rec(file, desc, status) { report.push({ file, desc, status }); }

async function expand(page) {
  await page.evaluate(() => {
    const ID = '__shotfix__'; let s = document.getElementById(ID);
    if (!s) { s = document.createElement('style'); s.id = ID; document.head.appendChild(s); }
    s.textContent = `html,body,#app{height:auto!important;min-height:100%!important;overflow:visible!important}
      .el-container{height:auto!important;min-height:100vh!important}
      .el-main{height:auto!important;max-height:none!important;overflow:visible!important}
      .el-scrollbar,.el-scrollbar__wrap,.el-scrollbar__view{max-height:none!important;height:auto!important;overflow:visible!important}
      .el-table,.el-table__inner-wrapper,.el-table__body-wrapper{max-height:none!important;height:auto!important;overflow:visible!important}`;
  });
  await page.evaluate(async () => { const n = ms => new Promise(r => setTimeout(r, ms));
    const h = Math.max(document.body.scrollHeight, document.documentElement.scrollHeight);
    for (let y = 0; y <= h; y += 500) { window.scrollTo(0, y); await n(40); } window.scrollTo(0, 0); });
  await sleep(400);
}
async function shot(page, name, desc, full = true) {
  seq++;
  const file = String(seq).padStart(2, '0') + '-' + name + '.png';
  try { if (full) await expand(page); await page.screenshot({ path: path.join(outDir, file), fullPage: full }); rec(file, desc || name, 'OK'); console.log('SHOT ' + file + '  ' + (desc || '')); }
  catch (e) { rec(file, desc || name, 'SHOT-ERR ' + e.message); console.log('SHOT-ERR ' + file + ' ' + e.message); }
  return file;
}
async function go(page, hash) { await page.goto(base + '/#' + hash, { waitUntil: 'networkidle2', timeout: 30000 }).catch(() => {}); await sleep(2000); }

async function clickText(page, text, wait = 800) {
  const ok = await page.evaluate(t => {
    const norm = s => (s || '').replace(/\s+/g, '');
    const b = [...document.querySelectorAll('button,.el-button')].find(x => norm(x.textContent).includes(norm(t)) && !x.disabled && x.offsetParent !== null);
    if (b) { b.click(); return true; } return false;
  }, text);
  if (ok) await sleep(wait);
  return ok;
}
// 表格行内按钮：按行文本匹配行，再点行内指定按钮
async function clickRowButton(page, rowMatch, btnText, wait = 800) {
  // 遍历所有匹配行，点第一个含“可点击的目标按钮”的行（避免命中旧的同名行）
  const ok = await page.evaluate((rm, bt) => {
    const norm = s => (s || '').replace(/\s+/g, '');
    const rows = [...document.querySelectorAll('.el-table__row')].filter(r => norm(r.textContent).includes(norm(rm)));
    for (const row of rows) {
      const b = [...row.querySelectorAll('button')].find(x => norm(x.textContent).includes(norm(bt)) && !x.disabled);
      if (b) { b.click(); return true; }
    }
    return false;
  }, rowMatch, btnText);
  if (ok) await sleep(wait);
  return ok;
}
async function checkRow(page, rowMatch) {
  return await page.evaluate(rm => {
    const norm = s => (s || '').replace(/\s+/g, '');
    const row = [...document.querySelectorAll('.el-table__row')].find(r => norm(r.textContent).includes(norm(rm)));
    if (!row) return false; const cb = row.querySelector('.el-checkbox'); if (cb) { cb.click(); return true; } return false;
  }, rowMatch);
}
async function hasMsgBox(page) { return !!(await page.$('.el-message-box')); }
async function msgBoxConfirm(page) { await page.evaluate(() => { const b = document.querySelector('.el-message-box__btns .el-button--primary'); if (b) b.click(); }); await sleep(1000); }
// 用原生 setter + 派发 input/change/blur，可靠更新 Element Plus 的 v-model（不依赖可点击坐标）
async function fillByPlaceholder(page, ph, value) {
  return await page.evaluate((p, val) => {
    const el = [...document.querySelectorAll('.el-dialog input,.el-dialog textarea')].find(i => (i.getAttribute('placeholder') || '').includes(p));
    if (!el) return false;
    const setter = Object.getOwnPropertyDescriptor(el.tagName === 'TEXTAREA' ? window.HTMLTextAreaElement.prototype : window.HTMLInputElement.prototype, 'value').set;
    setter.call(el, val);
    el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); el.dispatchEvent(new Event('blur', { bubbles: true }));
    return true;
  }, ph, value);
}
async function setNumberByLabel(page, label, value) {
  return await page.evaluate((lab, val) => {
    const it = [...document.querySelectorAll('.el-dialog .el-form-item')].find(i => (i.querySelector('.el-form-item__label')?.textContent || '').includes(lab));
    const el = it && it.querySelector('input'); if (!el) return false;
    const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
    setter.call(el, String(val));
    el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); el.dispatchEvent(new Event('blur', { bubbles: true }));
    return true;
  }, label, value);
}
// 点 el-tabs 标签页（不是 button）
async function clickTab(page, text, wait = 800) {
  const ok = await page.evaluate(t => { const norm = s => (s || '').replace(/\s+/g, ''); const el = [...document.querySelectorAll('.el-tabs__item,[role=tab]')].find(x => norm(x.textContent).includes(norm(t))); if (el) { el.click(); return true; } return false; }, text);
  if (ok) await sleep(wait); return ok;
}
async function dialogButton(page, text) { // 点弹窗里的按钮（创建/保存）
  const ok = await page.evaluate(t => { const norm = s => (s || '').replace(/\s+/g, ''); const b = [...document.querySelectorAll('.el-dialog button,.el-dialog .el-button')].find(x => norm(x.textContent).includes(norm(t)) && !x.disabled); if (b) { b.click(); return true; } return false; }, text);
  if (ok) await sleep(1200); return ok;
}

(async () => {
  const browser = await puppeteer.launch({ headless: 'new', args: ['--no-sandbox', '--disable-gpu', '--disable-dev-shm-usage', '--hide-scrollbars'] });
  const page = await browser.newPage();
  await page.setViewport({ width: 1700, height: 920, deviceScaleFactor: 1.25 });
  await page.goto(base + '/', { waitUntil: 'domcontentloaded' });
  await page.evaluate(() => { localStorage.setItem('spm.role', 'SystemAdmin'); localStorage.setItem('spm.actor', 'CONTOSO\\svc-monitoring'); });

  const TESTPOL = '测试策略-冷数据' + Date.now().toString().slice(-5);

  // ============ 运维总览 ============
  try { await go(page, '/overview'); await shot(page, 'overview', '运维总览（红黄预警/风险Site/服务器健康/Content DB/慢请求）'); } catch (e) { console.log('overview ' + e.message); }

  // ============ Site 决策中心 + 详情 ============
  try {
    await go(page, '/sites'); await shot(page, 'sites', 'Site 决策中心列表');
    let sid = await page.evaluate(async () => { try { const r = await fetch('/api/dashboard/sites?page=1&pageSize=1', { headers: { 'X-User': 'CONTOSO\\svc-monitoring', 'X-Role': 'SystemAdmin' } }); const j = await r.json(); return j.items?.[0]?.id ?? null; } catch { return null; } });
    if (sid) { await go(page, '/sites/' + sid); await shot(page, 'site-detail', 'Site 详情（7维评分/趋势/相关预警）'); }
  } catch (e) { console.log('sites ' + e.message); }

  // ============ IIS / API 分析 ============
  try { await go(page, '/iis'); await shot(page, 'iis', 'IIS/API 分析（Top慢请求 + 慢请求明细）'); } catch (e) { console.log('iis ' + e.message); }

  // ============ SQL 压力（真实 DMV）============
  try { await go(page, '/sql'); await shot(page, 'sql', 'SQL 压力分析（真实 DMV：连接/等待/文件IO/索引/AG）'); } catch (e) { console.log('sql ' + e.message); }

  // ============ 预警中心：确认 / 关闭 ============
  try {
    await go(page, '/alerts'); await shot(page, 'alerts', '预警中心（SLA概览带 + 列表 + 操作列）');
    if (await clickText(page, '确认')) { if (await hasMsgBox(page)) { await shot(page, 'alert-ack-prompt', '点“确认”→弹出确认备注输入框', false); await msgBoxConfirm(page); await shot(page, 'alert-ack-done', '确认成功（toast）', false); } }
    if (await clickText(page, '关闭')) { if (await hasMsgBox(page)) { await shot(page, 'alert-close-prompt', '点“关闭”→弹出关闭原因输入框', false); await msgBoxConfirm(page); await shot(page, 'alert-close-done', '关闭成功（toast）', false); } }
    await go(page, '/alerts'); await shot(page, 'alerts-after', '操作后预警列表（状态变化）');
  } catch (e) { console.log('alerts ' + e.message); }

  // ============ 规则配置：改阈值 + 保存 ============
  try {
    await go(page, '/rules'); await shot(page, 'rules', '规则配置（阈值/启停/保存）');
    if (await clickText(page, '保存')) { await sleep(600); await shot(page, 'rule-save-done', '规则保存（toast）', false); }
  } catch (e) { console.log('rules ' + e.message); }

  // ============ Agent 管理 ============
  try { await go(page, '/agents'); await shot(page, 'agents', 'Agent 管理（各采集 Agent 在线/心跳）'); } catch (e) { console.log('agents ' + e.message); }

  // ============ 报表中心：切 Tab ============
  try {
    await go(page, '/reports'); await shot(page, 'reports-daily', '报表中心 - 日报');
    for (const t of ['周报', '月报', '拆分建议']) { if (await clickTab(page, t)) { await sleep(900); await shot(page, 'reports-' + t, '报表中心 - ' + t); } }
  } catch (e) { console.log('reports ' + e.message); }

  // ============ 归档与还原（重点：全生命周期）============
  try {
    await go(page, '/archive'); await shot(page, 'archive-overview', '归档与还原首页（成效/存储条/策略/归档项）');

    // 1) 编辑存储设置
    if (await clickText(page, '编辑存储设置')) { await sleep(700); await shot(page, 'archive-storage-dialog', '存储设置弹窗（后端/根目录/还原入口可改，加密只读）', false);
      await dialogButton(page, '保存'); await sleep(600);
      if (await hasMsgBox(page)) await msgBoxConfirm(page); // 若提示重启
      await shot(page, 'archive-storage-saved', '存储设置已保存', false); }

    // 2) 新建归档策略（可执行：指向演示冷数据文件夹，需审批，minMB=0）
    await go(page, '/archive');
    if (await clickText(page, '新建归档策略')) { await sleep(700);
      await fillByPlaceholder(page, '财务站点冷数据', TESTPOL);
      await fillByPlaceholder(page, 'sp.contoso.local', 'https://sp.contoso.local/sites/archive');
      await fillByPlaceholder(page, '留空', '/sites/archive/Shared Documents');
      await fillByPlaceholder(page, '.docx,.xlsx', '.zip,.iso');
      await setNumberByLabel(page, '最小文件', 0);
      await shot(page, 'archive-policy-dialog', '新建归档策略表单（含归档前需审批/自动归档开关）', false);
      await dialogButton(page, '创建'); await sleep(1000);
      await shot(page, 'archive-policy-created', '策略创建成功，策略表新增一行（模式=人工审批）'); }

    // 3) 扫描候选
    if (await clickRowButton(page, TESTPOL, '扫描候选')) { await sleep(1500); await shot(page, 'archive-scan-done', '扫描候选完成（toast: 候选/新建数）', false); }
    await go(page, '/archive'); await shot(page, 'archive-after-scan', '扫描后归档项列表（出现 Candidate 项）');

    // 取本次扫描新建候选项的 archiveId（按文件名取最新一条 → 唯一定位行，避免历史同名行干扰）
    const picked = await page.evaluate(async () => {
      const r = await fetch('/api/archive/items?status=Candidate', { headers: { 'X-User': 'CONTOSO\\svc-monitoring', 'X-Role': 'SystemAdmin' } });
      const j = await r.json(); const items = j.items || [];
      const latest = n => items.filter(i => (i.fileName || '') === n).sort((a, b) => (a.archiveId < b.archiveId ? 1 : -1))[0];
      return { a: latest('legacy-image.iso') && latest('legacy-image.iso').archiveId, b: latest('quarterly-backup.zip') && latest('quarterly-backup.zip').archiveId };
    });
    console.log('picked A(单条)=' + picked.a + '  B(批量)=' + picked.b);

    // 4) 审批单项（按 archiveId 唯一定位）
    if (picked.a && await clickRowButton(page, picked.a, '审批')) { if (await hasMsgBox(page)) { await shot(page, 'archive-approve-confirm', '审批确认框', false); await msgBoxConfirm(page); } await sleep(900); await shot(page, 'archive-approved', '审批成功 → 状态 Approved'); }

    // 5) 归档单项 → 删源 + SHA256
    await go(page, '/archive'); await sleep(500);
    if (picked.a && await clickRowButton(page, picked.a, '归档')) { if (await hasMsgBox(page)) { await shot(page, 'archive-archive-confirm', '归档确认框（将校验SHA256/建占位/删源）', false); await msgBoxConfirm(page); } await sleep(1800); await shot(page, 'archive-archived', '归档成功 → 状态 Archived + SHA256'); }

    // 6) 还原单项
    await go(page, '/archive'); await sleep(500);
    if (picked.a && await clickRowButton(page, picked.a, '还原')) { if (await hasMsgBox(page)) { await shot(page, 'archive-restore-confirm', '还原确认框', false); await msgBoxConfirm(page); } await sleep(1800); await shot(page, 'archive-restored', '还原成功 → 状态 Restored'); }

    // 7) 批量审批 + 批量归档（quarterly-backup.zip，按 archiveId）
    await go(page, '/archive'); await sleep(500);
    if (picked.b && await checkRow(page, picked.b)) { await sleep(300);
      if (await clickText(page, '批量审批')) { if (await hasMsgBox(page)) { await shot(page, 'archive-batch-approve-confirm', '批量审批确认框', false); await msgBoxConfirm(page); } await sleep(900); await shot(page, 'archive-batch-approved', '批量审批完成'); } }
    await go(page, '/archive'); await sleep(500);
    if (picked.b && await checkRow(page, picked.b)) { await sleep(300);
      if (await clickText(page, '批量归档')) { if (await hasMsgBox(page)) { await shot(page, 'archive-batch-archive-confirm', '批量归档确认框', false); await msgBoxConfirm(page); } await sleep(1800); await shot(page, 'archive-batch-archived', '批量归档完成'); } }

    // 8) 立即执行自动归档
    await go(page, '/archive');
    if (await clickText(page, '立即执行自动归档')) { if (await hasMsgBox(page)) { await shot(page, 'archive-autorun-confirm', '立即执行自动归档确认框', false); await msgBoxConfirm(page); } await sleep(1200); await shot(page, 'archive-autorun-done', '自动归档执行结果（toast）', false); }

    // 9) 按状态过滤：已归档
    await go(page, '/archive'); await shot(page, 'archive-final', '归档项最终状态总览');
  } catch (e) { console.log('archive ' + e.message); await shot(page, 'archive-error', '归档流程异常: ' + e.message, false); }

  // ============ 用户自助还原页 ============
  try {
    const aid = await page.evaluate(async () => { try { const r = await fetch('/api/archive/items?status=Archived', { headers: { 'X-User': 'CONTOSO\\svc-monitoring', 'X-Role': 'SystemAdmin' } }); const j = await r.json(); return j.items?.[0]?.archiveId ?? null; } catch { return null; } });
    if (aid) { await go(page, '/restore?archiveId=' + encodeURIComponent(aid)); await shot(page, 'restore-portal', '最终用户自助还原页（文件信息 + 还原按钮）');
      if (await clickText(page, '还原到原位置')) { if (await hasMsgBox(page)) { await shot(page, 'restore-portal-confirm', '自助还原确认框', false); await msgBoxConfirm(page); } await sleep(1500); await shot(page, 'restore-portal-done', '自助还原结果'); } }
  } catch (e) { console.log('restore-portal ' + e.message); }

  await browser.close();
  fs.writeFileSync(path.join(outDir, '_report.json'), JSON.stringify(report, null, 2));
  console.log('DONE  共 ' + report.length + ' 张截图 -> ' + outDir);
})().catch(e => { console.error('FATAL', e.message); process.exit(1); });
