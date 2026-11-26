/** 归档中心"归档文件预览"页为什么空白：抓全部控制台/网络事件。 */
import { createRequire } from "node:module";
import path from "node:path";

const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const id = process.argv[2] || "ARC-20260920-4512998e64";
const url = `http://192.0.2.3:5000/#/preview/${encodeURIComponent(id)}`;

const browser = await puppeteer.launch({
  executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
  args: ["--no-sandbox"],
  defaultViewport: { width: 1600, height: 1000 },
});
const page = await browser.newPage();
await page.evaluateOnNewDocument(() => {
  const origFetch = window.fetch;
  window.fetch = function (input, init) {
    const u = typeof input === "string" ? input : (input && input.url) || String(input);
    const rec = { u, t: Date.now() };
    window.__fetchLog = window.__fetchLog || [];
    window.__fetchLog.push(rec);
    if (init && init.signal) {
      init.signal.addEventListener("abort", () => {
        rec.aborted = true;
        rec.stack = new Error("abort").stack;
      });
    }
    const p = origFetch.apply(this, arguments);
    return p.then(
      (r) => { rec.status = r.status; return r; },
      (e) => { rec.err = String(e); throw e; },
    );
  };
  window.addEventListener("unhandledrejection", (e) => {
    window.__rejections = window.__rejections || [];
    window.__rejections.push(String((e.reason && e.reason.message) || e.reason));
  });
  // 捕获 ElMessage（会自动消失，过了 20s 就看不到了）
  window.__msgs = [];
  document.addEventListener("DOMContentLoaded", () => {
    new MutationObserver((muts) => {
      for (const m of muts) {
        for (const n of m.addedNodes) {
          if (n.nodeType === 1 && n.classList && n.classList.contains("el-message")) {
            window.__msgs.push(n.innerText);
          }
        }
      }
    }).observe(document.body, { childList: true, subtree: true });
  });
  // XHR 埋点：查看器用的是 XHR 不是 fetch
  const XO = XMLHttpRequest.prototype.open;
  const XS = XMLHttpRequest.prototype.send;
  window.__xhr = [];
  XMLHttpRequest.prototype.open = function (method, url) {
    this.__u = String(url);
    window.__xhr.push({ u: this.__u, method });
    return XO.apply(this, arguments);
  };
  XMLHttpRequest.prototype.send = function () {
    const rec = window.__xhr[window.__xhr.length - 1];
    this.addEventListener("loadend", () => {
      if (rec) { rec.status = this.status; rec.state = this.readyState; rec.resp = (this.responseType || "text"); }
    });
    this.addEventListener("error", () => { if (rec) rec.error = "error"; });
    this.addEventListener("abort", () => { if (rec) rec.error = "abort"; });
    return XS.apply(this, arguments);
  };
});
page.on("console", (m) => console.log(`[console.${m.type()}] ${m.text()}`));
page.on("pageerror", (e) => console.log(`[pageerror] ${e.message}`));
page.on("request", (r) => { if (r.url().includes("/api/")) console.log(`[req] ${r.method()} ${r.url().slice(0, 180)}`); });
page.on("response", (r) => {
  if (r.url().includes("/api/")) console.log(`[res] ${r.status()} ${r.headers()["content-type"] || ""} len=${r.headers()["content-length"] || "?"} ${r.url().slice(0, 180)}`);
});
page.on("requestfailed", (r) => console.log(`[fail] ${r.failure()?.errorText} ${r.url().slice(0, 180)}`));
page.on("response", (r) => { if (r.status() >= 300) console.log(`[!${r.status()}] ${r.url().slice(0, 200)}`); });

await page.goto(url, { waitUntil: "domcontentloaded", timeout: 60000 });
await new Promise((r) => setTimeout(r, 20000));
const st = await page.evaluate(() => ({
  canvas: !!document.querySelector("#host canvas"),
  hostHtml: (document.getElementById("host") || {}).innerHTML?.slice(0, 300) || "(no #host)",
  bodyText: document.body.innerText.replace(/\s+/g, " ").slice(0, 400),
  fetchLog: (window.__fetchLog || []).map((f) => `${f.status ?? "-"}${f.aborted ? " ABORTED" : ""} ${f.u.slice(0, 120)}`),
  abortedStack: (window.__fetchLog || []).filter((f) => f.aborted).map((f) => f.stack).slice(0, 1),
  rejections: window.__rejections || [],
  messages: Array.from(document.querySelectorAll(".el-message")).map((e) => e.innerText),
  capturedMsgs: window.__msgs || [],
  xhr: (window.__xhr || []).map((x) => `${x.status ?? "-"}${x.error ? " " + x.error : ""} ${x.u.slice(0, 110)}`),
  canvases: document.querySelectorAll("canvas").length,
  hostChildren: Array.from(document.querySelectorAll("div[style*='f2f3f5']")).map((d) => d.children.length + "/" + d.innerHTML.slice(0, 120)),
}));
console.log(JSON.stringify(st, null, 2));
await page.screenshot({ path: path.join(repo, "output", "center-preview-debug.png") });
await browser.close();
