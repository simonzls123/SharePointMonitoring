/**
 * 多 Agent 并发领取任务（claim）的原子性压测
 *
 * 目的：验证"多台归档 Agent 同时抢同一个队列"时，每个任务**至多被领取一次**
 *      （中心用的是 UPDATE TOP(1) WITH (UPDLOCK, READPAST) + OUTPUT）。
 *
 * 前置：调用方先用 SQL 造好 N 个待领取任务（ArchivePending，指定 site_url），
 *      本脚本负责：注册假 Agent（心跳）→ 并发领取 → 断言不重不漏 → 打印结论。
 *      跑完请调用方自行清理测试任务/登记（脚本会打印清理用 SQL）。
 *
 * 用法：
 *   $env:API_URL='http://192.0.2.3:5000'
 *   $env:AGENT_TOKEN='<归档 Agent token>'
 *   $env:CLAIMTEST_SITE='http://claimtest.local/sites/a'
 *   $env:CLAIMTEST_COUNT='30'
 *   node scripts/check-claim-atomicity.mjs
 */
const base = process.env.API_URL || "http://192.0.2.3:5000";
const token = process.env.AGENT_TOKEN || "";
const site = process.env.CLAIMTEST_SITE || "http://claimtest.local/sites/a";
const expected = Number(process.env.CLAIMTEST_COUNT || "30");
const agents = Number(process.env.CLAIMTEST_AGENTS || "8");

if (!token) { console.error("缺少 AGENT_TOKEN"); process.exit(2); }

const H = { "X-Agent-Token": token, "Content-Type": "application/json" };
const problems = [];
const ok = (cond, label, extra = "") => {
  console.log(`${cond ? "PASS" : "FAIL"} ${label}${extra ? " — " + extra : ""}`);
  if (!cond) problems.push(label);
};

async function heartbeat(agentId) {
  const r = await fetch(base + "/api/archive/agent/heartbeat", {
    method: "POST", headers: H,
    body: JSON.stringify({
      agentId, version: "claimtest-1.0", status: "Online", machineName: "CLAIMTEST",
      siteUrl: site, siteUrls: [site], agentRole: "ARCHIVE", workerLeaseSeconds: 60,
      workers: [{ slot: 1, status: "Idle" }],
    }),
  });
  return r.status;
}

async function claim(agentId) {
  const r = await fetch(base + "/api/archive/agent/jobs/claim", {
    method: "POST", headers: H,
    body: JSON.stringify({ agentId, siteUrl: site, siteUrls: [site], leaseSeconds: 300, max: 1 }),
  });
  if (r.status === 204) return null;
  if (!r.ok) throw new Error(`claim ${r.status}: ${await r.text()}`);
  return r.json();
}

const agentIds = Array.from({ length: agents }, (_, i) => `CLAIMTEST-${i + 1}`);
console.log(`中心=${base} 站点=${site} 期望任务数=${expected} 并发 Agent=${agents}`);

// 1) 注册假 Agent（心跳即登记 archive_agent_site，claim 才认这些站点）
for (const id of agentIds) {
  const st = await heartbeat(id);
  if (st !== 200) { console.error(`心跳失败 ${id}: ${st}`); process.exit(2); }
}
ok(true, `已注册 ${agents} 个假 Agent 并绑定 ${site}`);

// 2) 并发领取：轮询直到全部领完（每个 Agent 每次领 1 个）
const claimed = [];
const rounds = 20;
for (let round = 1; round <= rounds; round++) {
  const results = await Promise.all(agentIds.map((id) => claim(id).catch((e) => ({ error: String(e) }))));
  const errs = results.filter((x) => x && x.error);
  if (errs.length) { console.error("领取出错:", errs.slice(0, 3)); break; }
  const got = results.filter(Boolean);
  if (got.length === 0) break;
  for (const j of got) claimed.push(j);
  console.log(`  第 ${round} 轮：领到 ${got.length} 个（累计 ${claimed.length}）`);
}

// 3) 断言：不重不漏
const ids = claimed.map((j) => j.jobId ?? j.id ?? j.job_id);
const uniq = new Set(ids);
ok(claimed.length === expected, `领取总数 = 期望 ${expected}`, `实际 ${claimed.length}`);
ok(uniq.size === claimed.length, "没有同一任务被领取两次", `唯一 ${uniq.size} / 总数 ${claimed.length}`);
const versions = claimed.map((j) => j.claimVersion ?? j.claim_version);
ok(versions.every((v) => v === 1 || v === undefined), "首次领取的 claim_version 都为 1",
   `取值集合 ${[...new Set(versions)].join(",")}`);

// 4) 领完之后再领应当为空（队列已空）
const after = await Promise.all(agentIds.map((id) => claim(id)));
ok(after.every((x) => x === null), "队列领空后再领全部返回 204（无重复发放）",
   `非空个数 ${after.filter(Boolean).length}`);

console.log("");
console.log("清理用 SQL（由调用方执行）：");
console.log(`  DELETE FROM archive_job WHERE site_url = '${site}';`);
console.log(`  DELETE FROM archive_agent_site WHERE agent_id LIKE 'CLAIMTEST-%';`);
console.log(`  DELETE FROM archive_agent_worker WHERE agent_id LIKE 'CLAIMTEST-%';`);
console.log(`  DELETE FROM server_node WHERE agent_id LIKE 'CLAIMTEST-%';`);
console.log("");
if (problems.length === 0) console.log("✅ 全部通过（claim 原子性 OK）");
else console.log(`❌ 未通过：${problems.join(", ")}`);
process.exit(problems.length === 0 ? 0 : 1);
