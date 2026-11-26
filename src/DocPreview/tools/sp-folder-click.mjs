/**
 * 复现"用户在 SP 文档库列表里点归档文档"的真实链路（真实 Edge + Windows 凭据）。
 * 用法：node sp-folder-click.mjs [列表URL] [文件名]
 */
import { createRequire } from "node:module";
import path from "node:path";
import fs from "node:fs";

const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const OUT = path.join(repo, "docs", "prd-archive-agent", "images", "sp-folder-click");
fs.mkdirSync(OUT, { recursive: true });

const listUrl = process.argv[2] ||
  "http://192.0.2.3/sites/ArchTest01/_layouts/15/start.aspx#/Shared%20Documents/Forms/AllItems.aspx?RootFolder=%2Fsites%2FArchTest01%2FShared%20Documents%2Fdp-demo&FolderCTID=0x01200045C40E452485E74788B89F9FD6962D5B";
const fileName = process.argv[3] || "功能介绍.docx";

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
  if (r.status() >= 300 || u.includes(":8080/s/") || u.includes(".docx")) {
    chain.push(`${r.status()} ${r.request().resourceType()} ${u.slice(0, 150)}`);
  }
});
page.on("framenavigated", (f) => { if (f === page.mainFrame()) chain.push("NAV " + f.url().slice(0, 150)); });

console.log("① 打开文档库列表:", listUrl.slice(0, 120));
await page.goto(listUrl, { waitUntil: "domcontentloaded" }).catch((e) => chain.push("goto: " + e.message.slice(0, 80)));
// MDS 异步内容加载慢时（应用池刚回收）要等文档链接出现，别用固定 sleep
{
  const base = fileName.replace(/\.[^.]+$/, "");
  const deadline = Date.now() + 90000;
  let found = false;
  while (Date.now() < deadline) {
    found = await page.evaluate((b) => Array.from(document.querySelectorAll("a[href]"))
      .some((a) => (a.textContent || "").replace(/\s|\*/g, "").includes(b) ||
                   decodeURIComponent(a.getAttribute("href") || "").includes(b)), base);
    if (found) break;
    await new Promise((r) => setTimeout(r, 2000));
  }
  console.log("① 列表文档链接出现:", found);
}
await page.screenshot({ path: path.join(OUT, "01-list.png") });

// 找到该文档的链接（列表里的文件名）
const link = await page.evaluate((name) => {
  const base = name.replace(/\.[^.]+$/, "");
  const as = Array.from(document.querySelectorAll("a"));
  const hit = as.find((a) => {
    const t = (a.textContent || "").replace(/\s|\*/g, "");
    const h = a.getAttribute("href") || "";
    return t.includes(name) || t === base || h.includes(encodeURIComponent(name)) || h.includes(encodeURIComponent(base));
  });
  return {
    hit: hit ? { text: (hit.textContent || "").trim(), href: hit.getAttribute("href"), onclick: (hit.getAttribute("onclick") || "").slice(0, 120) } : null,
    all: as.map((a) => `${(a.textContent || "").trim().slice(0, 22)} | ${(a.getAttribute("href") || "").slice(0, 90)}`).filter((s) => s.split("|")[0].trim()).slice(0, 40),
  };
}, fileName);
console.log("② 列表里的文档链接:", JSON.stringify(link.hit));
if (!link.hit) console.log("   页面上的全部链接:\n   " + link.all.join("\n   "));

if (!link.hit) {
  await browser.close();
  console.log("没在列表里找到文档链接；截图:", path.join(OUT, "01-list.png"));
  process.exit(1);
}

console.log("③ 点击文档名 …");
const before = chain.length;
// 真实鼠标点击（SP 的 onclick 需要真实 event 对象）
const box = await page.evaluate((name) => {
  const base = name.replace(/\.[^.]+$/, "");
  const as = Array.from(document.querySelectorAll("a"));
  const hit = as.find((a) => (a.textContent || "").replace(/\s|\*/g, "").includes(base));
  if (!hit) return null;
  hit.scrollIntoView({ block: "center" });
  const r = hit.getBoundingClientRect();
  return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
}, fileName);
console.log("   链接坐标:", JSON.stringify(box));

const popups = [];
browser.on("targetcreated", (t) => { if (t.type() === "page") popups.push(t.url()); });
const client = await page.createCDPSession();
await client.send("Browser.setDownloadBehavior", { behavior: "allow", downloadPath: path.join(OUT, "downloads") }).catch(() => {});
await client.send("Page.setDownloadBehavior", { behavior: "allow", downloadPath: path.join(OUT, "downloads") }).catch(() => {});

if (box) await page.mouse.click(box.x, box.y);
await new Promise((r) => setTimeout(r, 6000));
await page.waitForSelector("#host canvas", { timeout: 30000 }).catch(() => {});
await new Promise((r) => setTimeout(r, 4000));
await page.screenshot({ path: path.join(OUT, "02-after-click.png") });

const state = await page.evaluate(() => ({
  url: location.href,
  title: document.title,
  canvas: document.querySelectorAll("canvas").length,
  text: document.body.innerText.replace(/\s+/g, " ").slice(0, 300),
  msgs: Array.from(document.querySelectorAll(".el-message, .ms-dialog, .ms-core-dialogTitle")).map((e) => e.innerText.slice(0, 120)),
}));
console.log("④ 点击后：", JSON.stringify(state, null, 2));
console.log("   新开标签/弹窗:", popups.join(" , ") || "(无)");
const dl = path.join(OUT, "downloads");
if (fs.existsSync(dl)) console.log("   下载目录:", fs.readdirSync(dl).join(" , ") || "(空)");

// ⑥ 中键点击（= 用户"在新标签打开"，绕过 SP 的 onclick 处理器，等价于浏览器直接请求该 URL）
console.log("⑥ 中键点同一个链接（新标签打开）…");
popups.length = 0;
const tabPromise = new Promise((resolve) => {
  browser.once("targetcreated", async (t) => { if (t.type() === "page") resolve(await t.page()); });
});
if (box) await page.mouse.click(box.x, box.y, { button: "middle" });
const newPage = await Promise.race([tabPromise, new Promise((r) => setTimeout(() => r(null), 15000))]);
if (!newPage) {
  console.log("   没有新标签");
} else {
  await newPage.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" }).catch(() => {});
  await newPage.waitForSelector("#host canvas", { timeout: 60000 }).catch(() => {});
  await new Promise((r) => setTimeout(r, 3000));
  const st2 = await newPage.evaluate(() => ({
    url: location.href,
    title: document.title,
    canvas: document.querySelectorAll("canvas").length,
    badges: (document.getElementById("badges") || {}).innerText || "",
  }));
  console.log("   新标签状态：", JSON.stringify(st2, null, 2));
  await newPage.screenshot({ path: path.join(OUT, "03-middle-click-newtab.png") });
}
console.log("⑤ 请求链：\n  " + [...new Set(chain.slice(before - 3))].slice(0, 14).join("\n  "));
console.log("截图：", path.join(OUT, "02-after-click.png"));
await browser.close();
