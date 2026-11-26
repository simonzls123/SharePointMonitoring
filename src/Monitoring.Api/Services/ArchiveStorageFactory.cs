using Archive.Core.Abstractions;
using Archive.Core.Storage;

namespace Monitoring.Api.Services;

/// <summary>
/// 归档存储工厂：按配置组合存储后端 + 可选静态加密装饰器。
/// 配置节 Archive：
///   Backend = Local | AzureBlob（默认 Local）
///   StorageRoot = 本地/SMB 根目录（Local）
///   AzureBlob:ConnectionString / Container（AzureBlob）
///   EncryptionKey = 32 字节 base64 密钥或口令（配置则启用 AES-256 静态加密）
/// </summary>
public static class ArchiveStorageFactory
{
    /// <summary>按显式参数组合存储后端 + 可选静态加密装饰器。后端/根目录/容器可来自 DB 覆盖层，密钥仅来自配置。</summary>
    public static IArchiveStorage Create(string backend, string storageRoot, string azureContainer,
        string? azureConnectionString, string? encryptionKey, IEnumerable<string>? fallbackRoots = null)
    {
        IArchiveStorage storage = (backend ?? "Local").ToLowerInvariant() switch
        {
            "azureblob" => new AzureBlobArchiveStorage(
                azureConnectionString ?? throw new InvalidOperationException("缺少 Archive:AzureBlob:ConnectionString（切换 Azure Blob 后端前需先在服务器配置连接串）"),
                string.IsNullOrWhiteSpace(azureContainer) ? "sp-archive" : azureContainer),
            // fallbackRoots：历史上用过的存储根目录（换根目录后老归档还能读到），见 LocalArchiveStorage 注释。
            _ => new LocalArchiveStorage(storageRoot, fallbackRoots)
        };

        if (!string.IsNullOrWhiteSpace(encryptionKey))
            storage = new EncryptingArchiveStorage(storage, EncryptingArchiveStorage.DeriveKey(encryptionKey));

        return storage;
    }

    /// <summary>兼容旧签名：仅从配置构建。</summary>
    public static IArchiveStorage Create(IConfiguration config, string defaultRoot)
        => Create(config["Archive:Backend"] ?? "Local",
            config["Archive:StorageRoot"] ?? defaultRoot,
            config["Archive:AzureBlob:Container"] ?? "sp-archive",
            config["Archive:AzureBlob:ConnectionString"],
            config["Archive:EncryptionKey"],
            ParseFallbackRoots(config["Archive:StorageRootFallbacks"]));

    /// <summary>解析回退根目录：分号/换行分隔（环境变量与 appsettings 都好写）。</summary>
    public static string[] ParseFallbackRoots(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value!.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(v => v.Trim())
                .Where(v => v.Length > 0)
                .ToArray();
}
