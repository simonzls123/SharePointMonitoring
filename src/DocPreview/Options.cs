namespace DocPreview;

/// <summary>PRD §15 的 Preview 段。</summary>
public sealed class PreviewOptions
{
    /// <summary>调用方 API Key → 调用方名称（写进审计的 caller）。</summary>
    public Dictionary<string, string> ApiKeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>readUrl / writeUrl 的 Host 白名单（SSRF 防护，PRD §11.2）。</summary>
    public string[] AllowedHosts { get; set; } = Array.Empty<string>();

    /// <summary>单文件大小上限，超过返回 file_too_large。</summary>
    public long MaxBytes { get; set; } = 314_572_800;

    /// <summary>同时进行的取流请求上限。</summary>
    public int MaxConcurrentStreams { get; set; } = 32;

    public int SessionTtlSeconds { get; set; } = 1800;

    public int MaxSessionTtlSeconds { get; set; } = 28_800;

    public bool EditEnabled { get; set; } = true;

    /// <summary>审计目录（JSON Lines，按 yyyyMM 分文件）。</summary>
    public string AuditPath { get; set; } = "logs/audit";

    /// <summary>业务文件接口的连接/读取超时（秒）。</summary>
    public int UpstreamTimeoutSeconds { get; set; } = 120;
}

/// <summary>PRD §15 的 Conversion 段。</summary>
public sealed class ConversionOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>私有 LibreOffice Runtime（PRD §5：不装 MSI，随发布包携带）。</summary>
    public string SofficePath { get; set; } = "runtime/libreoffice/program/soffice.com";

    public string CacheRoot { get; set; } = "cache/convert";

    public string TempRoot { get; set; } = "temp";

    /// <summary>并发转换数（PRD §6.1 默认 2）。</summary>
    public int MaxConcurrent { get; set; } = 2;

    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>同一份内容并发请求合并成一次转换（PRD §7）。</summary>
    public bool SingleFlight { get; set; } = true;

    /// <summary>排队上限，超过返回 conversion_queue_full。</summary>
    public int QueueLimit { get; set; } = 64;

    /// <summary>缓存目录保留天数（清理任务用）。</summary>
    public int CacheRetentionDays { get; set; } = 30;
}

/// <summary>PRD §15 的 Repair 段。</summary>
public sealed class RepairOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>文本抢救上限（避免巨型文件把内存打爆）。</summary>
    public int SalvageMaxBytes { get; set; } = 16 * 1024 * 1024;
}
