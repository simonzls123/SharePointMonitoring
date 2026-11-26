namespace Monitoring.Api.Contracts;

/// <summary>
/// 农场盘点上报（PRD 容量风险数据生产者）。
///
/// 现场缺口（2026-09-22）：`web_application` / `content_database` / `site_collection` /
/// `site_daily_snapshot` **只有 DbSeeder 写**（种子是 sp.contoso.local、5-31 的假值），
/// 运行期没有任何生产者 → 容量风险页、容量预警（rule 51/52）、站点风险评分的容量维度全是假数据。
///
/// 本契约由农场侧采集器（Access.Collector 的盘点源，走 SharePoint SOM）上报，
/// 内容全部是**真实值**：站点集存储用量（SPSite.Usage.Storage）、所属内容库、
/// 内容库所在的 SQL 实例、网站集所有者与只读状态。
/// </summary>
public sealed record FarmInventoryRequest(
    string? AgentId,
    string? MachineName,
    string? FarmId,
    DateTime? CollectedAtUtc,
    List<InventoryWebApplication>? WebApplications,
    List<InventorySiteCollection>? SiteCollections);

public sealed record InventoryWebApplication(
    string Url,
    string? Name,
    string? AppPool,
    List<InventoryContentDatabase>? ContentDatabases);

public sealed record InventoryContentDatabase(
    string Name,
    string? SqlServer,
    int? SiteCount,
    long? SizeBytes,
    string? Status);

public sealed record InventorySiteCollection(
    string Url,
    string? Owner,
    string? SecondaryOwner,
    string? LockState,
    string? ContentDatabaseName,
    string? WebApplicationUrl,
    long? StorageBytes,
    long? DocumentCount,
    int? LibraryCount,
    int? ListCount,
    int? WebCount,
    // 站点集 GUID（SPSite.ID）：用户级访问热度上报要把 sp_view_access.SiteId 填对
    Guid? SiteId = null);
