using System;

namespace Archive.Core.Access
{
    /// <summary>
    /// SharePoint 审计时间 → UTC 的正确换算（现场事故，2026-09-22）。
    ///
    /// `SPAuditEntry.Occurred` 返回的**已经是 UTC 时刻**，但 Kind 是 Unspecified。
    /// 直接调用 `.ToUniversalTime()`：对 Unspecified 值 .NET 会**按本地时区再减一次偏移**，
    /// 在 UTC+8 的机器上把时间整体提前 8 小时。现场实测：
    ///
    ///   · 17:29（本地）打开文档 → 审计里的 Occurred = 09:29（UTC）
    ///   · 经 `.ToUniversalTime()` 入库成 01:29 UTC（早 8 小时）：
    ///     `sp_audit_event.occurred_utc` 全表提前 8 小时（审计页时间显示错误）；
    ///   · AuditLogCollector 的 View 分支用 `OccurredUtc >= 上轮游标(UTC now)` 过滤，
    ///     时间被提前 8 小时后**永远小于游标** → `sp_view_access` 一条都不入库，
    ///     用户审计页"访问热度"永久空态。
    ///
    /// 正确做法：按值本身是 UTC 处理（只有 Kind 已知为 Local 时才做换算）。
    /// </summary>
    public static class SharePointAuditTime
    {
        public static DateTime ToUtc(DateTime value)
        {
            switch (value.Kind)
            {
                case DateTimeKind.Utc: return value;
                case DateTimeKind.Local: return value.ToUniversalTime();
                default: return DateTime.SpecifyKind(value, DateTimeKind.Utc);
            }
        }
    }
}
