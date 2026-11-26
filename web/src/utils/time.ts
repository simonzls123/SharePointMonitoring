/**
 * 时间解析统一入口。
 *
 * 背景（现场实测）：中心 API 序列化 .NET DateTime 时**不带时区后缀**，例如
 *   2026-09-21T18:55:12.345
 * 而 JS 的 `new Date("2026-09-21T18:55:12.345")` 按**本地时间**解析（ES 规范），
 * 于是 UTC 值被当成本地值 → 页面时间整体差一个时区（中国 +8 小时），
 * "心跳是否过期"这类判定也会全判错（现场 6 月心跳被判成"过期"，而刚上报的也一起被判过期）。
 *
 * 这里统一：没有时区后缀就补 'Z'（API 存的是 UTC），有时区后缀就原样解析。
 */

export function parseUtc(value?: string | null): Date | null {
  if (!value) return null
  const s = String(value).trim()
  if (!s) return null
  const hasZone = /[zZ]$|[+-]\d{2}:?\d{2}$/.test(s)
  const d = new Date(hasZone ? s : s + 'Z')
  return Number.isNaN(d.getTime()) ? null : d
}

/** 本地时间文本，如 2026-09-22 02:55:12 */
export function fmtDateTime(value?: string | null): string {
  const d = parseUtc(value)
  return d ? d.toLocaleString() : '-'
}

/** 短时间文本，如 09-22 02:55（列表用，完整值放 tooltip） */
export function fmtShort(value?: string | null): string {
  const d = parseUtc(value)
  if (!d) return value ? String(value).slice(0, 16) : '-'
  const p = (n: number) => String(n).padStart(2, '0')
  return `${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`
}

/** 距现在的分钟数（无法解析时不返回有限值，避免误判为“在线”） */
export function ageMinutes(value?: string | null): number {
  const d = parseUtc(value)
  if (!d) return Number.POSITIVE_INFINITY
  return (Date.now() - d.getTime()) / 60000
}
