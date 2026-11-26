/**
 * 判断 PDF 在真实 Edge 里到底渲染没有：
 *   打开目标 URL → 等一会儿 → 截图 → 报告是否发生了"下载"、页面 URL、以及截图里白色纸张占比。
 * 用法：node pdf-render-check.mjs <url> [输出png]
 */
import { createRequire } from "node:module";
import path from "node:path";
import fs from "node:fs";

const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));

const url = process.argv[2];
const out = process.argv[3] || path.join(repo, "output", "pdf-render-check.png");
if (!url) { console.error("用法: node pdf-render-check.mjs <url> [out.png]"); process.exit(2); }

const browser = await puppeteer.launch({
  executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
  args: ["--no-sandbox"],
  defaultViewport: { width: 1400, height: 900 },
});
const page = await browser.newPage();
await page.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" });
const events = [];
const rangeHits = [];
page.on("response", (r) => {
  if (r.url().includes("pdf") || r.url().includes("/content")) {
    const range = r.request().headers()["range"] || "";
    if (range) rangeHits.push(`${r.status()} Range:${range}`);
    events.push(`${r.status()} ${r.headers()["content-type"]} ${range ? "[" + range + "] " : ""}${r.url().slice(0, 80)}`);
  }
});
page.on("requestfailed", (r) => events.push(`FAIL ${r.failure()?.errorText} ${r.url().slice(0, 80)}`));
const client = await page.createCDPSession();
await client.send("Browser.setDownloadBehavior", { behavior: "allow", downloadPath: path.join(repo, "output", "pdf-downloads") }).catch(() => {});

await page.goto(url, { waitUntil: "domcontentloaded", timeout: 60000 }).catch((e) => events.push("goto: " + e.message.slice(0, 80)));
await new Promise((r) => setTimeout(r, 9000));
const info = await page.evaluate(() => ({
  url: location.href.slice(0, 120),
  title: document.title.slice(0, 80),
  embeds: document.querySelectorAll("embed,object").length,
  bodyLen: document.body ? document.body.innerHTML.length : -1,
}));
await page.screenshot({ path: out });
const dl = path.join(repo, "output", "pdf-downloads");
console.log(JSON.stringify({
  info,
  events: [...new Set(events)].slice(0, 12),
  rangeRequests: rangeHits.length,
  rangeSample: [...new Set(rangeHits)].slice(0, 6),
  downloads: fs.existsSync(dl) ? fs.readdirSync(dl) : [],
  shot: out,
}, null, 2));
await browser.close();
