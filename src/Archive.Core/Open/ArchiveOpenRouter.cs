using System;
using System.Collections.Generic;

namespace Archive.Core.Open
{
    public enum ArchiveOpenAction
    {
        /// <summary>未归档：交给 SharePoint 原管道处理。</summary>
        PassThrough,
        /// <summary>归档文档的读请求：由只读代理返回真实内容（inline，支持 Range）。</summary>
        ServeReadOnly,
        /// <summary>归档文档的 WebDAV 属性查询：返回只读元数据。</summary>
        ServeReadOnlyProperties,
        /// <summary>归档文档的能力查询：声明支持读、不声明 LOCK（Office 因此以只读打开）。</summary>
        ServeOptions,
        /// <summary>写请求：403 拒绝。</summary>
        DenyWrite
    }

    public sealed class ArchiveOpenDecision
    {
        public ArchiveOpenAction Action { get; set; }
        public int StatusCode { get; set; } = 200;
        public bool Inline { get; set; }
        public bool RangeSupported { get; set; }
        public bool ReadOnly { get; set; }
        public bool LockAdvertised { get; set; }
        public string? Reason { get; set; }
        public string? DenyHeader => ReadOnly ? "X-Archive-ReadOnly: 1" : null;
    }

    /// <summary>
    /// 归档文档的"只读打开"路由（PRD v3 R8）。放在核心库以便单元测试：
    /// WFE 上的 HttpModule 只把真实请求（方法 + 是否归档）交给这里决策，避免判断逻辑埋进 IIS 模块无法回归。
    ///
    /// 规则：
    ///  - GET/HEAD → 归档存储返回真实内容（inline + Range + 正确 Content-Length）；
    ///  - OPTIONS → 声明 DAV 但**不声明 LOCK**（拒绝 LOCK 会让 Office 以只读方式打开）；
    ///  - PROPFIND → 只读属性；
    ///  - PUT/POST/DELETE/MOVE/COPY/PROPPATCH/MKCOL/LOCK/UNLOCK/PATCH → 403 + X-Archive-ReadOnly；
    ///  - 其他未知方法在归档路径上一律 403（保守拒绝，避免绕过写保护）。
    /// </summary>
    public static class ArchiveOpenRouter
    {
        private static readonly HashSet<string> ReadMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "GET", "HEAD" };

        private static readonly HashSet<string> WriteMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "PUT", "POST", "DELETE", "MOVE", "COPY", "PROPPATCH", "MKCOL", "LOCK", "UNLOCK", "PATCH", "MERGE" };

        public static bool IsWriteMethod(string? method)
            => method != null && WriteMethods.Contains(method.Trim());

        public static ArchiveOpenDecision Decide(string? method, bool archived)
        {
            var m = (method ?? "GET").Trim().ToUpperInvariant();
            if (!archived)
                return new ArchiveOpenDecision
                { Action = ArchiveOpenAction.PassThrough, StatusCode = 200, Reason = "未归档，走 SharePoint 原管道" };

            if (ReadMethods.Contains(m))
                return new ArchiveOpenDecision
                {
                    Action = ArchiveOpenAction.ServeReadOnly, StatusCode = 200, Inline = true,
                    RangeSupported = true, ReadOnly = true, LockAdvertised = false,
                    Reason = "归档文档只读读取"
                };

            if (m == "OPTIONS")
                return new ArchiveOpenDecision
                {
                    Action = ArchiveOpenAction.ServeOptions, StatusCode = 200, ReadOnly = true,
                    LockAdvertised = false, Reason = "声明只读能力（不含 LOCK）"
                };

            if (m == "PROPFIND")
                return new ArchiveOpenDecision
                {
                    Action = ArchiveOpenAction.ServeReadOnlyProperties, StatusCode = 207,
                    ReadOnly = true, Reason = "只读属性"
                };

            return new ArchiveOpenDecision
            {
                Action = ArchiveOpenAction.DenyWrite, StatusCode = 403, ReadOnly = true,
                Reason = WriteMethods.Contains(m)
                    ? "归档文档禁止写入（" + m + "）"
                    : "归档路径上的未知方法被拒绝（" + m + "）"
            };
        }
    }
}
