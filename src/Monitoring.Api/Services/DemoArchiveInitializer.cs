using System.Text;
using Archive.Core.SharePoint;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

/// <summary>
/// 演示归档初始化：向本地模拟 SharePoint 写入冷数据演示文件，并确保一个可执行的演示策略，
/// 使「扫描候选 → 审批 → 归档 → 还原」闭环可在单进程端到端跑通（验收 AC-16~19）。
/// 仅在开发/演示环境启用；生产由真实 SharePoint 与 Archive.Agent 承担。
/// </summary>
public static class DemoArchiveInitializer
{
    public const string PolicyName = "演示可执行归档策略";
    public const string DemoFolder = "/sites/archive/Shared Documents";

    public static async Task InitAsync(MonitoringDbContext db, LocalFileSharePointGateway gateway, DateTime nowUtc)
    {
        // 写入两个 400 天前修改的冷数据演示文件
        var cold = nowUtc.AddDays(-400);
        gateway.PutFile($"{DemoFolder}/quarterly-backup.zip", Encoding.UTF8.GetBytes(new string('Z', 64 * 1024)), cold);
        gateway.PutFile($"{DemoFolder}/legacy-image.iso", Encoding.UTF8.GetBytes(new string('I', 48 * 1024)), cold);

        if (!await db.ArchivePolicies.AnyAsync(p => p.Name == PolicyName))
        {
            db.ArchivePolicies.Add(new ArchivePolicy
            {
                Name = PolicyName,
                ScopeSiteUrl = "https://sp.contoso.local/sites/archive",
                FolderPath = DemoFolder,
                LastModifiedDays = 180,
                MinFileSizeMb = 0,
                IncludeExtensions = ".zip,.iso",
                ExcludePaths = "/Legal,/Records",
                // 演示策略走【需审批】闭环：扫描→候选→审批→归档→还原（最完整、可端到端演示与测试的路径）。
                // 自动归档/免审批是另一类策略的开关（ArchivePolicy.AutoArchive + AutoArchiveBackgroundService），
                // 由用户按需在策略上启用，不影响本演示策略。
                RequireApproval = true,
                Enabled = true,
                CreatedBy = "system",
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc
            });
            await db.SaveChangesAsync();
        }
    }
}
