/**
 * 验证"归档预览"超链接列：在经典文档库里点这一列（不是点文件名），应直接进我们的只读预览。
 * 用法：node sp-preview-column-click.mjs <目标文件名关键字>
 */
import { createRequire } from "node:module";
import path from "node:path";
import fs from "node:fs";

const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const OUT = path.join(repo, "docs", "prd-archive-agent", "images", "preview-link-column");
fs.mkdirSync(OUT, { recursive: true });

// 用法：
//   node sp-preview-column-click.mjs <文件名关键字> [子文件夹]
//   node sp-preview-column-click.mjs <完整列表URL> <文件名关键字>     ← 传 URL 时用于 2019 现代库等
const arg2 = process.argv[2] || "live-preview-sample.docx";
const isUrl = /^https?:\/\//i.test(arg2);
const needle = isUrl ? (process.argv[3] || "demo2019.docx") : arg2;
const folder = isUrl ? "" : (process.argv[3] || "");
const listUrl = isUrl ? arg2
  : "http://192.0.2.3/sites/ArchTest01/Shared Documents/Forms/AllItems.aspx" +
    (folder ? "?RootFolder=" + encodeURIComponent("/sites/ArchTest01/Shared Documents/" + folder) : "");

const browser = await puppeteer.launch({
  executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
  args: ["--no-sandbox"],
  defaultViewport: { width: 1600, height: 1000 },
});
const page = await browser.newPage();
page.setDefaultNavigationTimeout(90000);
await page.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" });

const chain = [];
page.on("response", (r) => {
  const u = r.url();
  if (r.status() >= 300 || u.includes(":8080/s/") || u.includes("spspreview")) chain.push(`${r.status()} ${u.slice(0, 150)}`);
});
page.on("framenavigated", (f) => { if (f === page.mainFrame()) chain.push("NAV " + f.url().slice(0, 150)); });

console.log("① 打开经典文档库:", listUrl);
await page.goto(listUrl, { waitUntil: "domcontentloaded" }).catch((e) => chain.push("goto: " + e.message.slice(0, 80)));
// MDS 异步页 + 首次编译可能较慢：轮询等"归档预览"列的链接出现（最多 90s）
{
  const deadline = Date.now() + 90000;
  let ok = false;
  while (Date.now() < deadline) {
    try {
      ok = await page.evaluate((n) => Array.from(document.querySelectorAll("a[href]"))
        .some((a) => decodeURIComponent(a.getAttribute("href") || "").includes(n) &&
                     (a.getAttribute("href") || "").includes("spspreview=1")), needle);
    } catch { ok = false; }
    if (ok) break;
    await new Promise((r) => setTimeout(r, 2000));
  }
  console.log("① 列表里出现归档预览链接:", ok);
}
await page.screenshot({ path: path.join(OUT, "01-list-with-column.png") });

const found = await page.evaluate((n) => {
  const as = Array.from(document.querySelectorAll("a[href]"));
  const hit = as.find((a) => decodeURIComponent(a.getAttribute("href") || "").includes(n) &&
                            (a.getAttribute("href") || "").includes("spspreview=1"));
  if (!hit) {
    return {
      hit: null,
      headers: Array.from(document.querySelectorAll("th")).map((t) => (t.innerText || "").trim()).slice(0, 12),
    };
  }
  hit.scrollIntoView({ block: "center" });
  const r = hit.getBoundingClientRect();
  return { hit: { text: (hit.innerText || "").trim().slice(0, 30), href: hit.getAttribute("href") }, x: r.left + r.width / 2, y: r.top + r.height / 2 };
}, needle);
console.log("② 找到「归档预览」列链接:", JSON.stringify(found));
if (!found.hit) { console.log("   表头:", (found.headers || []).join(" | ")); await browser.close(); process.exit(1); }

const before = chain.length;
console.log("③ 点击这一列（真实鼠标）…");
const popups = [];
browser.on("targetcreated", (t) => { if (t.type() === "page") popups.push(t); });
await page.mouse.click(found.x, found.y);
await page.waitForSelector("#host canvas", { timeout: 25000 }).catch(() => {});
await new Promise((r) => setTimeout(r, 6000));
await page.screenshot({ path: path.join(OUT, "02-after-click-preview.png") });
const st = await page.evaluate(() => ({
  url: location.href,
  title: document.title,
  canvas: document.querySelectorAll("canvas").length,
  pages: (document.body.innerText.match(/\d+ \/ \d+/) || [""])[0],
  hasDocText: document.body.innerText.includes("样式与排版验证"),
}));
console.log("④ 点击后:", JSON.stringify(st, null, 2));
if (popups.length) {
  console.log("④b 新开了标签页:", popups.length);
  for (const t of popups) {
    try {
      const p = await t.page();
      await new Promise((r) => setTimeout(r, 6000));
      const s2 = await p.evaluate(() => ({ url: location.href, title: document.title, canvas: document.querySelectorAll("canvas").length }));
      console.log("    新标签:", JSON.stringify(s2));
      if (s2.canvas) await p.screenshot({ path: path.join(OUT, "03-popup-preview.png") });
    } catch (e) { console.log("    新标签读取失败:", String(e.message).slice(0, 80)); }
  }
}
console.log("⑤ 请求链:\n  " + [...new Set(chain.slice(Math.max(0, before - 2)))].slice(0, 10).join("\n  "));
console.log("截图:", path.join(OUT, "02-after-click-preview.png"));
await browser.close();
