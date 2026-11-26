/**
 * 在 SP 文档库列表里真实点击某个链接（按 href 片段匹配），观察是否发生浏览器导航/下载。
 * 用法：node sp-click-one.mjs <href片段>
 */
import { createRequire } from "node:module";
import path from "node:path";
import fs from "node:fs";

const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const OUT = path.join(repo, "output", "sp-click");
fs.mkdirSync(OUT, { recursive: true });

const needle = process.argv[2] || "功能介绍.docx.url";
const listUrl = "http://192.0.2.3/sites/ArchTest01/_layouts/15/start.aspx#/Shared%20Documents/Forms/AllItems.aspx?RootFolder=%2Fsites%2FArchTest01%2FShared%20Documents%2Fdp-demo&FolderCTID=0x01200045C40E452485E74788B89F9FD6962D5B";

const browser = await puppeteer.launch({
  executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
  args: ["--no-sandbox"],
  defaultViewport: { width: 1600, height: 1000 },
});
const page = await browser.newPage();
page.setDefaultNavigationTimeout(60000);
await page.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" });

const chain = [];
page.on("console", (m) => console.log(`[console.${m.type()}] ${m.text().slice(0, 300)}`));
page.on("pageerror", (e) => console.log(`[pageerror] ${e.message.slice(0, 300)}`));
page.on("requestfailed", (r) => console.log(`[netfail] ${r.url().slice(0, 140)} ${r.failure()?.errorText || ""}`));
page.on("response", (r) => { if (r.status() >= 400) console.log(`[${r.status()}] ${r.url().slice(0, 160)}`); });
page.on("response", (r) => {
  const u = r.url();
  if (r.status() >= 300 || u.includes(".url") || u.includes(".docx") || u.includes(":8080/s/")) {
    chain.push(`${r.status()} ${r.request().resourceType()} ${u.slice(0, 140)}`);
  }
});
page.on("framenavigated", (f) => { if (f === page.mainFrame()) chain.push("NAV " + f.url().slice(0, 140)); });

await page.goto(listUrl, { waitUntil: "domcontentloaded" }).catch(() => {});
await new Promise((r) => setTimeout(r, 15000));
console.log("列表页文本前 200：", (await page.evaluate(() => document.body.innerText.replace(/\s+/g, " ").slice(0, 200))));
await page.screenshot({ path: path.join(OUT, "01-list.png") });

const as = await page.evaluate(() => Array.from(document.querySelectorAll("a")).map((a, i) => ({
  i, text: (a.textContent || "").trim(), href: a.getAttribute("href") || "", onclick: (a.getAttribute("onclick") || "").slice(0, 90),
})).filter((x) => x.href && !x.href.startsWith("javascript")));
console.log("列表里的链接：");
for (const a of as) console.log(`  [${a.i}] ${a.text.slice(0, 20)} | ${a.href.slice(0, 90)} ${a.onclick ? "| onclick=" + a.onclick : ""}`);

const idx = await page.evaluate((n) => {
  const as2 = Array.from(document.querySelectorAll("a"));
  for (let i = 0; i < as2.length; i++) {
    const h = as2[i].getAttribute("href") || "";
    if (decodeURIComponent(h).includes(n)) return i;
  }
  return -1;
}, needle);
if (idx < 0) { console.log("没找到匹配链接:", needle); await browser.close(); process.exit(1); }

const box = await page.evaluate((i) => {
  const a = document.querySelectorAll("a")[i];
  a.scrollIntoView({ block: "center" });
  const r = a.getBoundingClientRect();
  return { x: r.left + r.width / 2, y: r.top + r.height / 2, href: a.getAttribute("href"), onclick: (a.getAttribute("onclick") || "").slice(0, 120) };
}, idx);
console.log("目标链接：", JSON.stringify(box));

const client = await page.createCDPSession();
const dlDir = path.join(OUT, "downloads");
await client.send("Browser.setDownloadBehavior", { behavior: "allow", downloadPath: dlDir }).catch(() => {});
const before = chain.length;
console.log("真实鼠标点击 …");
await page.mouse.click(box.x, box.y);
await new Promise((r) => setTimeout(r, 9000));
await page.screenshot({ path: path.join(OUT, "02-after.png") });

console.log("点击后 URL:", page.url().slice(0, 160));
const st = await page.evaluate(() => ({ url: location.href, canvas: document.querySelectorAll("canvas").length, text: document.body.innerText.replace(/\s+/g, " ").slice(0, 200) }));
console.log("页面状态:", JSON.stringify(st));
console.log("请求链：\n  " + [...new Set(chain.slice(Math.max(0, before - 2)))].slice(0, 12).join("\n  "));
if (fs.existsSync(dlDir)) console.log("下载目录:", fs.readdirSync(dlDir).join(" , ") || "(空)");
await browser.close();
