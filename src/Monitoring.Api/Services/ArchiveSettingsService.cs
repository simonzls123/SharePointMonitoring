using Archive.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Contracts;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

/// <summary>
/// 归档存储设置服务：有效值 = DB 覆盖层（archive_storage_setting，可在线编辑） ?? appsettings 配置默认。
/// 仅开放“安全子集”：存储后端 / 存储根目录 / Azure 容器 / 还原入口 URL / 只读打开入口 URL。
/// 加密密钥不在此处管理（仅 Archive:EncryptionKey 配置/密钥库），页面只读显示已启用/未启用。
/// 后端/根目录改动影响启动时构建的存储单例 → 需重启 API 生效；两个入口 URL 都在建任务时现取 → 即时生效。
/// </summary>
public sealed class ArchiveSettingsService
{
    private readonly MonitoringDbContext _db;
    private readonly IConfiguration _cfg;
    private readonly AuditService _audit;
    private readonly IClock _clock;

    public ArchiveSettingsService(MonitoringDbContext db, IConfiguration cfg, AuditService audit, IClock clock)
    {
        _db = db; _cfg = cfg; _audit = audit; _clock = clock;
    }

    private static string? Nz(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public sealed record Effective(string Backend, string? StorageRoot, string AzureContainer,
        string RestoreUrlBase, string? OpenUrlBase, bool Encrypted, ArchiveStorageSetting? Override);

    /// <summary>有效设置 = DB 覆盖 ?? 配置默认。</summary>
    public async Task<Effective> GetEffectiveAsync()
    {
        var ov = await _db.ArchiveStorageSettings.AsNoTracking().FirstOrDefaultAsync();
        var backend = Nz(ov?.Backend) ?? _cfg["Archive:Backend"] ?? "Local";
        var root = Nz(ov?.StorageRoot) ?? Nz(_cfg["Archive:StorageRoot"]);
        var container = Nz(ov?.AzureContainer) ?? _cfg["Archive:AzureBlob:Container"] ?? "sp-archive";
        var restore = Nz(ov?.RestoreUrlBase) ?? Nz(_cfg["Archive:RestoreUrlBase"]) ?? "http://localhost:5173/#/restore";
        var openUrl = Nz(ov?.OpenUrlBase) ?? Nz(_cfg["Archive:OpenUrlBase"]);
        var encrypted = !string.IsNullOrWhiteSpace(_cfg["Archive:EncryptionKey"]);
        return new Effective(backend, root, container, restore, openUrl, encrypted, ov);
    }

    /// <summary>占位快捷方式指向的“用户端还原页”基址（即时生效）。</summary>
    public async Task<string> GetRestoreUrlBaseAsync() => (await GetEffectiveAsync()).RestoreUrlBase;

    /// <summary>占位里的“只读打开入口”基址（即时生效；未配置时返回 null＝走中心自身的相对入口）。</summary>
    public async Task<string?> GetOpenUrlBaseAsync() => (await GetEffectiveAsync()).OpenUrlBase;

    /// <summary>归档页顶部信息条：存哪、是否加密、还原入口。</summary>
    public async Task<object> GetStorageInfoAsync()
    {
        var e = await GetEffectiveAsync();
        string location = string.Equals(e.Backend, "AzureBlob", StringComparison.OrdinalIgnoreCase)
            ? "Azure Blob 容器：" + e.AzureContainer
            : (e.StorageRoot ?? "(默认归档目录)");
        return new
        {
            backend = e.Backend,
            location,
            encrypted = e.Encrypted,
            encryptionAlgo = e.Encrypted ? "AES-256-CBC" : null,
            restoreUrlBase = e.RestoreUrlBase,
            openUrlBase = e.OpenUrlBase,
            note = "每个文件存为 {归档ID}.bin（正文）+ {归档ID}.json（元数据/SHA256）；校验通过前绝不删源。"
        };
    }

    /// <summary>编辑表单：当前有效值 + 是否被 DB 覆盖 + 加密只读状态 + 生效提示。</summary>
    public async Task<object> GetForEditAsync()
    {
        var e = await GetEffectiveAsync();
        return new
        {
            backend = e.Backend,
            storageRoot = e.StorageRoot,
            azureContainer = e.AzureContainer,
            restoreUrlBase = e.RestoreUrlBase,
            openUrlBase = e.OpenUrlBase,
            encrypted = e.Encrypted,
            encryptionAlgo = e.Encrypted ? "AES-256-CBC" : null,
            encryptionNote = "加密密钥仅在服务器配置 Archive:EncryptionKey（或密钥库）管理，出于安全不在页面显示/修改；换密钥会导致已加密归档无法解密。",
            azureConnConfigured = !string.IsNullOrWhiteSpace(_cfg["Archive:AzureBlob:ConnectionString"]),
            overridden = e.Override != null,
            updatedBy = e.Override?.UpdatedBy,
            updatedAt = e.Override?.UpdatedAt,
            restartNote = "存储后端 / 存储根目录 改动需重启 API 后生效；还原入口 URL 与只读打开入口 URL 即时生效（对之后新归档的文件生效，已有占位不回溯）。"
        };
    }

    /// <summary>更新覆盖层。返回是否需要重启 API 才能生效（后端/根目录/容器变化时为 true；两个入口 URL 不触发重启）。</summary>
    public async Task<bool> UpdateAsync(ArchiveSettingsRequest req, string actor)
    {
        var prev = await GetEffectiveAsync();
        var row = await _db.ArchiveStorageSettings.FirstOrDefaultAsync();
        if (row == null) { row = new ArchiveStorageSetting(); _db.ArchiveStorageSettings.Add(row); }
        row.Backend = Nz(req.Backend);
        row.StorageRoot = Nz(req.StorageRoot);
        row.AzureContainer = Nz(req.AzureContainer);
        row.RestoreUrlBase = Nz(req.RestoreUrlBase);
        row.OpenUrlBase = Nz(req.OpenUrlBase);
        row.UpdatedBy = actor;
        row.UpdatedAt = _clock.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "UpdateArchiveStorageSettings", "ArchiveStorageSetting", row.Id.ToString(),
            $"backend={row.Backend};root={row.StorageRoot};container={row.AzureContainer};restore={row.RestoreUrlBase};open={row.OpenUrlBase}");

        var now = await GetEffectiveAsync();
        return !string.Equals(prev.Backend, now.Backend, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(prev.StorageRoot ?? "", now.StorageRoot ?? "", StringComparison.Ordinal)
            || !string.Equals(prev.AzureContainer, now.AzureContainer, StringComparison.Ordinal);
    }
}
