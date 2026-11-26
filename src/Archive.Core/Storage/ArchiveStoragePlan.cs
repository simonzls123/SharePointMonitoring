using System;

namespace Archive.Core.Storage
{
    /// <summary>Agent 侧存储方案决策结果。</summary>
    public enum ArchiveStoragePlanAction
    {
        /// <summary>本地/UNC 明文写入。</summary>
        LocalPlain,
        /// <summary>本地/UNC + AES-256 静态加密写入。</summary>
        LocalEncrypted,
        /// <summary>中心要求加密，但 Agent 未配置密钥——必须失败，禁止明文落入"已加密"的归档库。</summary>
        EncryptionKeyMissing,
        /// <summary>Agent 尚不支持的后端（当前实现仅支持 Local/UNC；Azure Blob 由中心侧承担）。</summary>
        UnsupportedBackend
    }

    /// <summary>
    /// 存储方案决策（PRD v3 R7）。**放在核心库以便单元测试**：
    /// 之前 Agent 直接忽略中心下发的 storageBackend 与加密开关，会静默产生
    /// "中心以为加密、实际明文"以及"选了 Azure 却写本地"两类生产事故，这里把决策显式化并让上层按结果失败/加密。
    /// </summary>
    public static class ArchiveStoragePlan
    {
        public static ArchiveStoragePlanAction Resolve(string? backend, bool centerEncrypted, bool agentHasKey)
        {
            var b = (backend ?? string.Empty).Trim();
            var isLocal = b.Length == 0 || string.Equals(b, "Local", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(b, "UNC", StringComparison.OrdinalIgnoreCase);
            if (!isLocal) return ArchiveStoragePlanAction.UnsupportedBackend;

            if (!centerEncrypted) return ArchiveStoragePlanAction.LocalPlain;
            return agentHasKey ? ArchiveStoragePlanAction.LocalEncrypted : ArchiveStoragePlanAction.EncryptionKeyMissing;
        }

        /// <summary>决策对应的错误码（成功时返回 null）。</summary>
        public static string? ErrorCode(ArchiveStoragePlanAction action) => action switch
        {
            ArchiveStoragePlanAction.EncryptionKeyMissing => "EncryptionKeyMissing",
            ArchiveStoragePlanAction.UnsupportedBackend => "StorageBackendUnsupported",
            _ => null
        };

        /// <summary>决策对应的失败说明（成功时返回 null）。</summary>
        public static string? ErrorMessage(ArchiveStoragePlanAction action) => action switch
        {
            ArchiveStoragePlanAction.EncryptionKeyMissing =>
                "中心已启用归档静态加密，但本机未配置 EncryptionKey（请在 archiveagent.config.json 配置与中心一致的密钥）",
            ArchiveStoragePlanAction.UnsupportedBackend =>
                "中心下发的存储后端本 Agent 不支持（当前仅支持 Local/UNC；Azure Blob 由中心侧存储承担）",
            _ => null
        };
    }
}
