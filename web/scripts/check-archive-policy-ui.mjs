import { chromium } from "playwright";

const base = process.env.UI_URL || "http://192.0.2.3:5000";
const api = process.env.API_URL || base;
const H = { "X-User": "domain\\sp.admin", "X-Role": "SystemAdmin" };
const json = async (path, init) => {
  const r = await fetch(api + path, { headers: { ...H, "Content-Type": "application/json" }, ...init });
  return { status: r.status, body: r.status === 204 ? null : await r.json().catch(() => null) };
};
const problems = [];
const ok = (cond, label, extra = "") => { console.log(`${cond ? "PASS" : "FAIL"} ${label}${extra ? " — " + extra : ""}`); if (!cond) problems.push(label); };

const name = "codex-UI演练策略（可删）";
const site = "https://sp.contoso.local/sites/sss";
const folder = "/sites/sss/Shared Documents/codex-ui-probe";
const exts = ".docx,.xlsx";
const modifiedDays = 400;

const browser = await chromium.launch({ channel: "msedge", headless: true });
const page = await (await browser.newContext({ viewport: { width: 1600, height: 950 } })).newPage();
const errs = [];
page.on("pageerror", (e) => errs.push("PAGEERROR " + e.message));
page.on("console", (m) => { if (m.type() === "error" && !/favicon|Failed to load resource/.test(m.text())) errs.push("CONSOLE " + m.text()); });

await page.goto(`${base}/#/archive`, { waitUntil: "domcontentloaded" });
await page.waitForTimeout(4000);
await page.getByRole("tab", { name: /归档策略/ }).first().click();
await page.waitForTimeout(2000);
await page.getByRole("button", { name: /新建归档策略/ }).first().click();
await page.waitForTimeout(1500);
const dialog = page.locator(".el-dialog");
ok(await dialog.isVisible(), "新建策略对话框已打开");

const item = (label) => dialog.locator(".el-form-item", { hasText: label }).first();
await item("策略名称").locator("input").first().fill(name);
await item("Site 范围").locator("input").first().fill(site);
await item("文件夹(可空)").locator("input").first().fill(folder);
await item("最后修改超过").locator("input").first().fill(String(modifiedDays));
await item("包含扩展名").locator("input").first().fill(exts);

await dialog.getByRole("button", { name: "创建" }).click();
await page.waitForTimeout(2500);

const list = await json("/api/archive/policies");
const created = (list.body.items || []).find((p) => p.name === name);
ok(!!created, "策略已落库", created ? `id=${created.id}` : "");
if (created) {
  ok(created.scopeSiteUrl === site, "Site 范围正确", created.scopeSiteUrl);
  ok((created.folderPath || "") === folder, "目录正确", created.folderPath);
  ok(Number(created.lastModifiedDays) === modifiedDays, "条件(最后修改天数)正确", String(created.lastModifiedDays));
  ok((created.includeExtensions || "").replace(/\s/g, "") === exts, "扩展名条件正确", created.includeExtensions);
  ok(created.autoArchive !== true, "未开启自动归档（演练安全）", String(created.autoArchive));
  await page.waitForTimeout(1000);
  const shown = await page.locator(".el-table__body tr", { hasText: name }).count();
  ok(shown > 0, "列表已刷新出该策略");
}

console.log(`\n控制台/页面错误：${errs.length ? [...new Set(errs)].slice(0, 5).join(" | ") : "无"}`);
console.log(problems.length ? `\n❌ ${problems.length} 项未通过` : "\n✅ 归档策略 UI 新建全部通过");
if (created) console.log(`清理用 id：${created.id}`);
await browser.close();
process.exitCode = problems.length ? 1 : 0;
