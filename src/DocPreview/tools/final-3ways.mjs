/**
 * 最终三处打通取证（真实 Edge，非模拟）：
 *   A) SP 端：用 Windows 凭据打开占位文件 URL → 期望 302 落到 DocPreview 查看器并画出正文
 *   B) 归档中心：打开归档项详情/预览页 → 期望能看到该归档项
 *   C) WebDAV：由 final-3ways-dav.ps1 单独取证（映射盘 + 真实字节 + 只读拒绝）
 *
 * 用法：node final-3ways.mjs <archiveId> <文件名>
 */
import { createRequire } from "node:module";
import path from "node:path";
import fs from "node:fs";

const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));

const archiveId = process.argv[2] || "ARC-20260920-4512998e64";
const fileName = process.argv[3] || "功能介绍.docx";
const OUT = path.join(repo, "docs", "prd-archive-agent", "images", "final-3ways");
fs.mkdirSync(OUT, { recursive: true });

const SP = "http://192.0.2.3";
const CENTER = "http://192.0.2.3:5000";
const spUrl = `${SP}/sites/ArchTest01/Shared%20Documents/dp-demo/${encodeURIComponent(fileName)}`;
const evidence = {};

const browser = await puppeteer.launch({
  executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
  args: ["--no-sandbox"],
  defaultViewport: { width: 1600, height: 1000 },
});

// ---------- A) SP 端：点占位 → 在线预览 ----------
{
  const page = await browser.newPage();
  page.setDefaultNavigationTimeout(90000);
  const chain = [];
  page.on("response", (r) => {
    const u = r.url();
    if (r.status() >= 300 || u.includes(":8080/s/") || u.includes("/Shared%20Documents/")) chain.push(`${r.status()} ${u.slice(0, 150)}`);
  });
  await page.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" });
  // 401 质询 → 带凭据重试 → 302：首次导航会以 ERR_ABORTED 结束，这是正常链路，不能当成失败
  try { await page.goto(spUrl, { waitUntil: "domcontentloaded" }); }
  catch (e) { chain.push("goto: " + String(e.message).slice(0, 100)); }
  await page.waitForSelector("#host canvas", { timeout: 120000 }).catch(() => {});
  await new Promise((r) => setTimeout(r, 3000));
  const state = await page.evaluate(() => ({
    url: location.href,
    title: document.title,
    canvas: !!document.querySelector("#host canvas"),
    badges: (document.getElementById("badges") || {}).innerText || "",
    pages: (document.getElementById("pager") || {}).innerText || "",
  }));
  evidence.sp = { ...state, chain: [...new Set(chain)].slice(0, 10) };
  await page.screenshot({ path: path.join(OUT, "01-sp-click-to-preview.png") });
  await page.close();
}

// ---------- B) 归档中心：归档项详情 ----------
{
  const page = await browser.newPage();
  page.setDefaultNavigationTimeout(60000);
  // 中心也需要 Windows 身份（浏览器在"本地 Intranet"区域会自动带凭据；这里显式提供）
  await page.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" });
  for (const [file, url] of [
    ["02-center-list.png", `${CENTER}/#/items`],
    ["03-center-detail.png", `${CENTER}/#/preview/${encodeURIComponent(archiveId)}`],
  ]) {
    const logs = [];
    const onMsg = (m) => logs.push(`console.${m.type()}: ${m.text().slice(0, 200)}`);
    const onFail = (r) => logs.push(`FAILED ${r.status()} ${r.url().slice(0, 160)}`);
    page.on("console", onMsg);
    page.on("requestfailed", (r) => logs.push(`NETFAIL ${r.url().slice(0, 160)} ${r.failure()?.errorText || ""}`));
    page.on("response", onFail);
    await page.goto(url, { waitUntil: "domcontentloaded" });
    if (file.startsWith("03")) await page.waitForSelector("#host canvas", { timeout: 120000 }).catch(() => {});
    await new Promise((r) => setTimeout(r, 4000));
    await page.screenshot({ path: path.join(OUT, file) });
    const txt = await page.evaluate(() => document.body.innerText.replace(/\s+/g, " ").slice(0, 600));
    evidence[file] = { url: page.url(), text: txt, logs: logs.filter((l) => !l.startsWith("FAILED 200") && !l.includes("favicon")).slice(0, 25) };
    page.off("console", onMsg);
    page.off("requestfailed");
    page.off("response", onFail);
  }
  await page.close();
}

await browser.close();
console.log(JSON.stringify(evidence, null, 2));
