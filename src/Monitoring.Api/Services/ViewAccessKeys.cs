using System.Security.Cryptography;
using System.Text;

namespace Monitoring.Api.Services;

/// <summary>
/// sp_view_access 的聚合键：hash(siteId|user|doc|yyyyMMdd)。
///
/// **两个来源必须共用这一个键**，否则同一份访问会被算两遍：
///   · SharePoint 审计 View（Archive.Agent 上报，IngestService 用）
///   · IIS 日志访问热度（Access.Collector 上报，ArchiveService 用）
/// 键里带 siteId 是因为 sp_view_access 有唯一索引 ux_sp_view_access_group。
/// </summary>
public static class ViewAccessKeys
{
    public static string GroupKey(Guid siteId, string? user, string? doc, DateTime date)
    {
        var raw = $"{siteId}|{user}|{doc}|{date:yyyyMMdd}";
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }
}
