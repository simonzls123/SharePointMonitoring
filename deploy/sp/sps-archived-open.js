/*
 * SPS-ARCHIVED-OPEN —— 让 SharePoint 页面里"已归档快捷方式"的点击 = 浏览器在线预览。
 *
 * 为什么需要它（现场事实 2026-09-21）：
 *   文档库列表里 Office 文档的 <a> 带 onclick="CoreInvoke('CallSuiteExtensionControlFactory',…)"，
 *   点击由 SharePoint 自己的客户端脚本接管：
 *     · 装了 Office 的机器 → 交给本机 Word 打开（于是弹账号框、不是预览页）；
 *     · 没装 Office 的机器 → 脚本什么也不做（点了没反应）。
 *   两种情况浏览器都不会去请求文件 URL，WFE 上的只读代理/跳转模块根本没有机会介入。
 *
 * 这段脚本做的事很小：
 *   · 只接管"归档范围内 + Office/PDF 扩展名"的链接；
 *   · 悬停/按下时静默问一次归档中心"这个 URL 归档了吗"（中心 online-open/resolve）；
 *   · 确认已归档 → 拦掉 SharePoint 的点击处理，让浏览器自己去请求该 URL，
 *     于是命中 WFE 模块 → 302 → DocPreview 只读预览页；
 *   · 未归档/探测失败 → 完全不干预，保持 SharePoint 原有行为。
 */
(function () {
  "use strict";
  if (window.__spsArchivedOpenInstalled) return;
  window.__spsArchivedOpenInstalled = true;

  var CFG = {
    center: "http://192.0.2.3:5000",
    scopes: ["/sites/ArchTest01/"],
    ext: /\.(docx?|xlsx?|xlsm|docm|pptx?|pptm|pdf)$/i,
    sameTab: true,
    debug: false
  };

  var verdict = {};          // href -> true / false / null(探测中)
  var bypass = false;        // 我们自己重放点击时置位，避免递归

  function log() {
    if (CFG.debug && window.console) console.log.apply(console, ["[sps-archived-open]"].concat([].slice.call(arguments)));
  }

  function hrefOf(a) {
    try { return new URL(a.getAttribute("href"), location.href).href; } catch (e) { return null; }
  }

  function pathInScope(href) {
    var p;
    try { p = decodeURIComponent(new URL(href).pathname); } catch (e) { return false; }
    for (var i = 0; i < CFG.scopes.length; i++) {
      if (p.toLowerCase().indexOf(CFG.scopes[i].toLowerCase()) === 0) return true;
    }
    return false;
  }

  function linkFrom(target) {
    var el = target;
    while (el && el !== document && el.nodeType === 1) {
      if (el.tagName === "A" && el.getAttribute("href")) return el;
      el = el.parentNode;
    }
    return null;
  }

  function relevant(a) {
    var href = hrefOf(a);
    if (!href) return null;
    var path;
    try { path = decodeURIComponent(new URL(href).pathname); } catch (e) { return null; }
    if (!CFG.ext.test(path)) return null;
    if (!pathInScope(href)) return null;
    return { href: href, path: new URL(href).pathname };
  }

  function probe(a) {
    var info = relevant(a);
    if (!info) return;
    if (info.href in verdict) return verdict[info.href];
    verdict[info.href] = null;
    var url = CFG.center + "/api/archive/online-open/resolve"
      + "?siteUrl=" + encodeURIComponent(location.origin)
      + "&url=" + encodeURIComponent(info.path);
    return fetch(url, { credentials: "omit" })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (j) {
        verdict[info.href] = !!(j && j.archived);
        log("probe", info.path, "->", verdict[info.href]);
        return verdict[info.href];
      })
      .catch(function (e) { verdict[info.href] = false; log("probe failed", e); return false; });
  }

  /** 结果没回来之前先等一下（最多 1.5s）；否则现场表现就是"点了没反应"。 */
  function awaitVerdict(href, a) {
    var t0 = Date.now();
    return new Promise(function (resolve) {
      (function tick() {
        if (verdict[href] === true || verdict[href] === false) return resolve(verdict[href]);
        if (Date.now() - t0 > 1500) return resolve(verdict[href] === true);
        setTimeout(tick, 60);
      })();
    });
  }

  /** 页面渲染后就把本页"归档范围内的链接"批量预判掉（用户点之前结果就好了）。 */
  function prescan() {
    var as = document.querySelectorAll("a[href]");
    var n = 0;
    for (var i = 0; i < as.length && n < 40; i++) {
      if (relevant(as[i])) { probe(as[i]); n++; }
    }
    log("prescan links", n);
  }

  ["mouseover", "pointerdown", "focusin", "mousedown"].forEach(function (ev) {
    document.addEventListener(ev, function (e) {
      var a = linkFrom(e.target);
      if (a) probe(a);
    }, true);
  });

  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", prescan);
  else prescan();
  try {
    var mo = new MutationObserver(function () { clearTimeout(mo.__t); mo.__t = setTimeout(prescan, 400); });
    mo.observe(document.documentElement, { childList: true, subtree: true });
  } catch (e) { /* 老浏览器忽略 */ }

  document.addEventListener("click", function (e) {
    if (bypass) return;
    var a = linkFrom(e.target);
    if (!a) return;
    var info = relevant(a);
    if (!info) return;
    var v = verdict[info.href];
    if (v === true) { openPreview(e, info); return false; }
    if (v === false) { log("passthrough(not archived)", info.path); return; }
    // 判定还没回来：先拦下来，等结果
    e.preventDefault();
    e.stopPropagation();
    if (e.stopImmediatePropagation) e.stopImmediatePropagation();
    probe(a);
    awaitVerdict(info.href, a).then(function (ok) {
      if (ok) { log("open preview(deferred)", info.href); location.assign(info.href); return; }
      log("replay original click", info.path);
      bypass = true;
      try { a.click(); } catch (err) { location.assign(info.href); } finally { bypass = false; }
    });
    return false;
  }, true);

  function openPreview(e, info) {
    e.preventDefault();
    e.stopPropagation();
    if (e.stopImmediatePropagation) e.stopImmediatePropagation();
    log("open preview", info.href);
    if (CFG.sameTab) location.assign(info.href);
    else window.open(info.href, "_blank", "noopener");
  }
})();
