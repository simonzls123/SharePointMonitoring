/**
 * 生产级并发冒烟：按真实页面会打的接口，并发发一批请求，检查
 *   · 有没有 5xx / 超时
 *   · 延迟分布（p50/p95/max）
 *   · 返回体是否是合法 JSON（而不是错误页）
 * 非破坏性（只读接口）。
 *
 * 用法：node scripts/check-api-concurrency.mjs
 *      $env:API_URL='http://192.0.2.3:5000'; node scripts/check-api-concurrency.mjs
 */
const api = process.env.API_URL || 'http://192.0.2.3:5000'
const H = { 'X-User': 'domain\\sp.admin', 'X-Role': 'SystemAdmin' }
const CONCURRENCY = Number(process.env.CONCURRENCY || 8)
const ROUNDS = Number(process.env.ROUNDS || 4)

const endpoints = [
  '/health',
  '/api/dashboard/overview',
  '/api/agents',
  '/api/alerts?page=1&pageSize=50',
  '/api/archive/items?page=1&pageSize=50',
  '/api/archive/policies',
  '/api/rules',
  '/api/server-health/errors?withinMinutes=1440&page=1&pageSize=50',
  '/api/server-health/performance?withinMinutes=1440',
  '/api/sql/overview',
  '/api/sp-audit?page=1&pageSize=50',
  '/api/traffic/overview?withinMinutes=1440'
]

const stats = []
const failures = []

async function one(url) {
  const t0 = Date.now()
  try {
    const r = await fetch(api + url, { headers: H, signal: AbortSignal.timeout(20000) })
    const text = await r.text()
    const ms = Date.now() - t0
    const isJson = text.trim().startsWith('{') || text.trim().startsWith('[') || text.trim() === 'Healthy'
    stats.push({ url, status: r.status, ms })
    if (r.status >= 500) failures.push(`${r.status} ${url}`)
    else if (!isJson) failures.push(`非 JSON 响应 ${url}（前 40 字：${text.slice(0, 40)}）`)
  } catch (e) {
    const ms = Date.now() - t0
    stats.push({ url, status: 0, ms })
    failures.push(`请求异常 ${url}：${e.name === 'TimeoutError' ? '超时(>20s)' : e.message}`)
  }
}

// 预热（避免把首次 JIT/连接建立算进 p95）
await one('/health')
stats.length = 0

for (let round = 0; round < ROUNDS; round++) {
  const batch = []
  for (let i = 0; i < CONCURRENCY; i++) batch.push(one(endpoints[(round * CONCURRENCY + i) % endpoints.length]))
  await Promise.all(batch)
}

const ms = stats.map((s) => s.ms).sort((a, b) => a - b)
const pick = (q) => ms[Math.min(ms.length - 1, Math.floor(ms.length * q))]
const byEndpoint = {}
for (const s of stats) {
  byEndpoint[s.url] ??= { n: 0, max: 0 }
  byEndpoint[s.url].n++
  byEndpoint[s.url].max = Math.max(byEndpoint[s.url].max, s.ms)
}

console.log(`并发 ${CONCURRENCY} × ${ROUNDS} 轮，共 ${stats.length} 个请求 → ${api}`)
console.log(`延迟 ms：p50=${pick(0.5)}  p95=${pick(0.95)}  max=${ms[ms.length - 1]}`)
console.log('最慢的 6 个接口：')
for (const [url, v] of Object.entries(byEndpoint).sort((a, b) => b[1].max - a[1].max).slice(0, 6))
  console.log(`  ${String(v.max).padStart(6)} ms  ${url}  (${v.n} 次)`)

if (failures.length) {
  console.log(`\n❌ ${failures.length} 个失败：`)
  for (const f of [...new Set(failures)].slice(0, 15)) console.log('  ' + f)
  process.exitCode = 1
} else {
  console.log('\n✅ 全部成功，无 5xx / 无超时 / 全部合法 JSON')
}
