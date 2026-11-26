using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Monitoring.Infrastructure.Entities;

/// <summary>archive_policy 表（设计文档 29.13）。冷数据归档策略条件。</summary>
[Table("archive_policy")]
public class ArchivePolicy
{
    [Key] public long Id { get; set; }
    [MaxLength(200)] public string Name { get; set; } = string.Empty;
    [MaxLength(500)] public string? ScopeSiteUrl { get; set; }
    public Guid? ScopeListId { get; set; }
    [MaxLength(1000)] public string? FolderPath { get; set; }
    public int? LastModifiedDays { get; set; }
    public int? LastAccessDays { get; set; }
    public int? MinFileSizeMb { get; set; }
    /// <summary>最大文件大小（MB，PRD v3 R1）：超过不归档（避免把超大文件误纳入冷数据窗口）。</summary>
    public int? MaxFileSizeMb { get; set; }
    /// <summary>创建时间阈值（天，PRD v3 R1）：创建不足 N 天不归档。</summary>
    public int? CreatedDays { get; set; }
    /// <summary>访问统计窗口（天，PRD v3 R2，默认 365）。</summary>
    public int? AccessWindowDays { get; set; }
    /// <summary>窗口内访问次数上限（PRD v3 R2；0 = 只归档窗口内零访问文件）。</summary>
    public int? MaxAccessCountInWindow { get; set; }
    /// <summary>只归档"从未访问"文件（PRD v3 R2；无访问数据时的处理方式需显式开关）。</summary>
    public bool NeverAccessedOnly { get; set; }
    /// <summary>按文档库限定范围（PRD v3 R1；FolderPath 之外的另一种粒度）。</summary>
    [MaxLength(1000)] public string? ScopeListUrl { get; set; }
    /// <summary>执行窗口 HH:mm-HH:mm（PRD v3 R6）。</summary>
    [MaxLength(50)] public string? ScheduleWindow { get; set; }
    /// <summary>占位形态（PRD v3 R8）：ReadOnlyProxy / RecallOnly。</summary>
    [MaxLength(30)] public string? PlaceholderMode { get; set; } = "ReadOnlyProxy";
    /// <summary>是否允许只读在线打开（PRD v3 R8）。</summary>
    public bool OnlineOpenEnabled { get; set; } = true;
    public string? IncludeExtensions { get; set; }
    public string? ExcludePaths { get; set; }
    public bool RequireApproval { get; set; } = true;
    /// <summary>自动归档：命中候选后由后台定时任务自动「免审批 → 归档 → 删源」，零人工点击（含每轮限额等护栏）。默认关。</summary>
    public bool AutoArchive { get; set; } = false;
    public bool Enabled { get; set; } = true;
    [MaxLength(200)] public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>归档保留期（天）；到期后进入处置流程。null/0 = 永久保留。</summary>
    public int? RetentionDays { get; set; }
    /// <summary>到期处置动作：None（仅标记到期）/ Delete（删除归档与占位）。默认 None，需人工/合规审批后删除。</summary>
    [MaxLength(30)] public string? DispositionAction { get; set; } = "None";
}

/// <summary>
/// archive_storage_setting 表（单行，Id=1）。归档存储设置的“DB 覆盖层”：
/// 后端 / 根目录 / Azure 容器 / 还原入口 URL 可在管理页在线编辑（覆盖 appsettings 默认，留空=回退配置）。
/// 加密密钥不在此表/不进网页（仅 Archive:EncryptionKey 配置或密钥库管理），避免密钥可见/可改与换钥导致旧归档无法解密。
/// </summary>
[Table("archive_storage_setting")]
public class ArchiveStorageSetting
{
    [Key] public long Id { get; set; }
    [MaxLength(30)] public string? Backend { get; set; }          // Local | AzureBlob
    [MaxLength(500)] public string? StorageRoot { get; set; }     // Local 根目录 / SMB UNC
    [MaxLength(200)] public string? AzureContainer { get; set; }  // AzureBlob 容器
    [MaxLength(500)] public string? RestoreUrlBase { get; set; }  // 用户端还原页基址
    /// <summary>归档文件"只读打开入口"基址（占位 OpenUrl / Office 协议链接用它；页面可编辑，即时生效）。</summary>
    [MaxLength(500)] public string? OpenUrlBase { get; set; }
    [MaxLength(200)] public string? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>archive_item 表。归档项元数据与 Manifest 关键索引。PK 为 archive_id。</summary>
[Table("archive_item")]
public class ArchiveItem
{
    [Key, MaxLength(64)] public string ArchiveId { get; set; } = string.Empty;
    public long? PolicyId { get; set; }
    [MaxLength(100)] public string? FarmId { get; set; }
    [MaxLength(500)] public string? SiteUrl { get; set; }
    public Guid? WebId { get; set; }
    public Guid? ListId { get; set; }
    public int? ItemId { get; set; }
    public Guid? FileUniqueId { get; set; }
    [MaxLength(1000)] public string? OriginalUrl { get; set; }
    [MaxLength(260)] public string? FileName { get; set; }
    public long FileLength { get; set; }
    [MaxLength(64)] public string? Sha256 { get; set; }
    [MaxLength(200)] public string? ContentType { get; set; }
    [MaxLength(200)] public string? Author { get; set; }
    [MaxLength(200)] public string? Editor { get; set; }
    public DateTime? CreatedTime { get; set; }
    public DateTime? ModifiedTime { get; set; }
    [MaxLength(1000)] public string? StoragePath { get; set; }
    [MaxLength(1000)] public string? ManifestPath { get; set; }
    [MaxLength(1000)] public string? ShortcutUrl { get; set; }
    [MaxLength(50)] public string Status { get; set; } = "Candidate";
    public DateTime? ArchivedAt { get; set; }
    public DateTime? RestoredAt { get; set; }

    /// <summary>保留到期时间（归档时按策略 RetentionDays 计算）；到期后可处置。</summary>
    public DateTime? ExpireAt { get; set; }
    /// <summary>法务保全：置位后即使到期也不得处置（电子取证）。</summary>
    public DateTime? LegalHoldUntil { get; set; }
    /// <summary>是否为去重副本（内容 SHA256 与既有归档相同）。</summary>
    public bool IsDeduplicated { get; set; }
    /// <summary>幂等键：MD5(LOWER(site_url)+'|'+LOWER(original_url))，sql/34 唯一索引兜底，防并发/重复扫描重复建任务（PRD V1.1 R9）。
    /// 必须限定长度：EF 对 byte[] 默认 varbinary(max)，而 SQL Server 索引键列不允许 max 类型。</summary>
    [MaxLength(16)] public byte[]? UrlHash { get; set; }
}

/// <summary>
/// archive_content_ref 表：内容单实例索引（对标 Enterprise Vault SIS）。
/// 按内容 SHA256 记录首个归档与引用计数，用于去重统计与「若去重可节省空间」核算。
/// </summary>
[Table("archive_content_ref")]
public class ArchiveContentRef
{
    [Key, MaxLength(64)] public string Sha256 { get; set; } = string.Empty;
    [MaxLength(64)] public string CanonicalArchiveId { get; set; } = string.Empty;
    [MaxLength(1000)] public string? CanonicalStoragePath { get; set; }
    public long FileLength { get; set; }
    public int RefCount { get; set; }
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
}

/// <summary>archive_job 表。归档/还原任务队列，含租约锁与重试。</summary>
[Table("archive_job")]
public class ArchiveJob
{
    [Key] public long Id { get; set; }
    [MaxLength(50)] public string JobType { get; set; } = "Archive";
    [MaxLength(64)] public string? ArchiveId { get; set; }
    [MaxLength(50)] public string Status { get; set; } = "ArchivePending";
    public int Priority { get; set; }
    [MaxLength(200)] public string? LeaseOwner { get; set; }
    public DateTime? LeaseUntil { get; set; }
    public int RetryCount { get; set; }
    public int MaxRetry { get; set; } = 3;
    [MaxLength(200)] public string? RequestedBy { get; set; }
    public DateTime RequestedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    [MaxLength(100)] public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    [MaxLength(500)] public string? TargetOverridePath { get; set; }

    /// <summary>Agent 最近一次上报的进度（已处理字节数）。</summary>
    public long BytesProcessed { get; set; }
    [MaxLength(500)] public string? ProgressNote { get; set; }
    public DateTime? LastProgressAt { get; set; }

    /// <summary>任务归属网站集（claim 按 site 路由；创建时冗余自 archive_item.site_url，sql/34 回填存量）。</summary>
    [MaxLength(1000)] public string? SiteUrl { get; set; }
    /// <summary>吞吐（bytes/s），中心端按两次进度上报差值/时间差计算（PRD V1.1 R5）。</summary>
    public long? BytesPerSecond { get; set; }

    /// <summary>乐观并发令牌：防止多个 Agent 同时领取同一任务（双领取竞态）。每次领取递增。</summary>
    [ConcurrencyCheck] public int ClaimVersion { get; set; }
}

/// <summary>archive_agent_worker 表。worker 级心跳（PRD V1.1 R4，参考 spmove JobWorkerHeartbeat 模型）。
/// worker 身份 = AgentId:SiteUrl:Slot；租约过期（lease_expires_at &lt; now 且 status ∈ Running/Claiming）判为"心跳中断"。</summary>
[Table("archive_agent_worker")]
public class ArchiveAgentWorker
{
    [Key] public long Id { get; set; }
    [MaxLength(100)] public string AgentId { get; set; } = string.Empty;
    [MaxLength(1000)] public string? SiteUrl { get; set; }
    /// <summary>所在服务器名（PRD v3 R6；便于按服务器聚合槽位）。</summary>
    [MaxLength(200)] public string? MachineName { get; set; }
    /// <summary>Agent 版本（PRD v3 R6；升级编排与版本漂移检测）。</summary>
    [MaxLength(50)] public string? AgentVersion { get; set; }
    /// <summary>槽位号 1..WorkerSlots。</summary>
    public int WorkerSlot { get; set; }
    /// <summary>Running / Idle / Claiming / Stale / Offline。</summary>
    [MaxLength(30)] public string Status { get; set; } = "Idle";
    public long? CurrentJobId { get; set; }
    public long ProcessedBytes { get; set; }
    public long? BytesPerSecond { get; set; }
    public int SuccessCount { get; set; }
    public int FailureCount { get; set; }
    [MaxLength(2000)] public string? LastError { get; set; }
    public DateTime? HeartbeatAt { get; set; }
    public DateTime? LeaseExpiresAt { get; set; }
    public DateTime? StartedAt { get; set; }
}

/// <summary>
/// archive_agent_site 表：Agent 与网站集的绑定关系（PRD v3 R6，一机一 Agent 可绑定多网站集）。
/// 由心跳上报登记，claim 按本表过滤（Agent 只能领取已登记网站集的任务）。
/// </summary>
[Table("archive_agent_site")]
public class ArchiveAgentSite
{
    [Key] public long Id { get; set; }
    [MaxLength(100)] public string AgentId { get; set; } = string.Empty;
    [MaxLength(1000)] public string SiteUrl { get; set; } = string.Empty;
    [MaxLength(200)] public string? MachineName { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// archive_scan_item 表：FastScan（内容库直读，PRD v3 R4）发现的候选文件。
/// 与 archive_item 刻意分离——扫描结果不是归档项，只有 SOM 复核通过（Verified）才允许建 archive_item/archive_job，
/// 这样"数据库发现"与"删源决策"之间始终隔着一道复核闸门（R5）。
/// </summary>
[Table("archive_scan_item")]
public class ArchiveScanItem
{
    [Key] public long Id { get; set; }
    /// <summary>同一次 FastScan 运行的标识（Agent 生成），用于幂等去重与批次追踪。</summary>
    public Guid RunId { get; set; }
    public long PolicyId { get; set; }
    [MaxLength(500)] public string SiteUrl { get; set; } = string.Empty;
    public Guid? WebId { get; set; }
    public Guid? ListId { get; set; }
    [MaxLength(2000)] public string? DirName { get; set; }
    [MaxLength(260)] public string LeafName { get; set; } = string.Empty;
    /// <summary>规范化后的 server-relative URL（与 archive_item.original_url 对齐，用于复核与幂等）。</summary>
    [MaxLength(2000)] public string FullUrlNorm { get; set; } = string.Empty;
    public long FileLength { get; set; }
    public DateTime? ModifiedUtc { get; set; }
    public DateTime? CreatedUtc { get; set; }
    [MaxLength(500)] public string? HitReason { get; set; }
    /// <summary>Pending / Verified / Rejected / Queued（复核状态，PRD v3 R5）。</summary>
    [MaxLength(30)] public string ReviewStatus { get; set; } = "Pending";
    [MaxLength(500)] public string? ReviewError { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// doc_access_summary 表（PRD v3 R3）：按文档的访问热度汇总。
/// 由独立采集组件上报（IIS 日志 / SPAudit），中心侧据此判定策略里的"最近 N 天未访问""窗口内次数上限""从未访问"。
/// doc_url_norm 与 archive_item.original_url 归一化后对齐（AccessUrlNormalizer）。
/// </summary>
[Table("doc_access_summary")]
public class DocAccessSummaryEntity
{
    [Key] public long Id { get; set; }
    [MaxLength(500)] public string SiteUrl { get; set; } = string.Empty;
    [MaxLength(2000)] public string DocUrlNorm { get; set; } = string.Empty;
    public DateTime? LastAccessUtc { get; set; }
    public DateTime? LastViewUtc { get; set; }
    public DateTime? LastWriteUtc { get; set; }
    public int AccessCount30d { get; set; }
    public int AccessCount180d { get; set; }
    public int AccessCount365d { get; set; }
    [MaxLength(50)] public string? Sources { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// access_collector_state 表（PRD v3 R3）：采集组件水位与**可信起点**。
/// trustedSince 缺失或晚于策略窗口时，访问条件必须判为"数据不足"且不自动归档。
/// </summary>
[Table("access_collector_state")]
public class AccessCollectorStateEntity
{
    [Key] public long Id { get; set; }
    /// <summary>collectorId|siteUrl|source 的唯一键（SiteUrl 可空，故用拼接键）。</summary>
    [MaxLength(400)] public string CollectorKey { get; set; } = string.Empty;
    [MaxLength(100)] public string CollectorId { get; set; } = string.Empty;
    [MaxLength(500)] public string? SiteUrl { get; set; }
    [MaxLength(20)] public string Source { get; set; } = string.Empty;
    public DateTime? WatermarkUtc { get; set; }
    public DateTime? TrustedSinceUtc { get; set; }
    public DateTime? LastOkUtc { get; set; }
    [MaxLength(1000)] public string? LastError { get; set; }
}

/// <summary>
/// archive_open_audit 表（PRD v3 R8/A20）：归档内容"只读打开"与"写被拒绝"的审计。
/// 打开审计必须独立于归档/还原审计，便于回答"谁在什么时候打开了哪个归档文档、谁试图改它"。
/// </summary>
[Table("archive_open_audit")]
public class ArchiveOpenAudit
{
    [Key] public long Id { get; set; }
    [MaxLength(64)] public string ArchiveId { get; set; } = string.Empty;
    [MaxLength(200)] public string? Actor { get; set; }
    [MaxLength(64)] public string? ClientIp { get; set; }
    [MaxLength(20)] public string Method { get; set; } = "GET";
    /// <summary>Allowed / DeniedNoPermission / DeniedAnonymous / DeniedWrite / NotFound / Error。</summary>
    [MaxLength(30)] public string Result { get; set; } = string.Empty;
    [MaxLength(500)] public string? UserAgent { get; set; }
    public DateTime OccurredUtc { get; set; }
}

/// <summary>archive_scan_state 表。扫描水位/断点续扫（PRD V1.1 R7）：一策略一行。
/// 批次全部落库成功后才推进 watermark_utc/next_page_token；失败批次下轮重扫，靠幂等去重兜底。</summary>
[Table("archive_scan_state")]
public class ArchiveScanState
{
    [Key] public long PolicyId { get; set; }
    [MaxLength(500)] public string SiteUrl { get; set; } = string.Empty;
    /// <summary>Idle / Running / Paused / Failed。</summary>
    [MaxLength(30)] public string ScanStatus { get; set; } = "Idle";
    /// <summary>增量水位：只扫 modified_time &gt; watermark_utc 的文件。</summary>
    public DateTime? WatermarkUtc { get; set; }
    /// <summary>SOM 分页游标（断点续扫）。</summary>
    [MaxLength(200)] public string? NextPageToken { get; set; }
    public DateTime? LastScanStartedUtc { get; set; }
    public DateTime? LastScanCompletedUtc { get; set; }
    public long ItemsScannedTotal { get; set; }
    public long ItemsQueuedTotal { get; set; }
    [MaxLength(2000)] public string? LastError { get; set; }
}

/// <summary>archive_event 表。归档/删除/还原/失败全程审计。</summary>
[Table("archive_event")]
public class ArchiveEvent
{
    [Key] public long Id { get; set; }
    [MaxLength(64)] public string? ArchiveId { get; set; }
    public long? JobId { get; set; }
    [MaxLength(100)] public string EventType { get; set; } = string.Empty;
    [MaxLength(200)] public string? Actor { get; set; }
    [MaxLength(100)] public string? Source { get; set; }
    public string? Message { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// archive_site_tree 表（2026-09-19 新增）：**管理中心"选择归档目录"用的目录树目录表**。
///
/// 背景（现场口径对齐）：归档页原来的"从扫描结果选文件夹"只显示"最近扫描命中过的目录"，
/// 用户要先扫才能选，且看不到没扫描过的站点/目录；用户要求"管理中心能打开 SP 里**所有网站集**的树结构，
/// 选一个目录，在该目录里设定条件"。
///
/// 数据来源：Agent 侧读**配置库 SiteMap（全部网站集）+ 内容库 AllDocs（DISTINCT DirName）/ Lists（文档库）**，
/// 按站点整片上报（`POST /api/archive/agent/tree`），中心只做存储与组装（中心本身没有农场 SQL 直读权限）。
/// 中心是按 `site_url + path` 覆盖式 upsert，因此目录被删掉后下一轮上报会自然消失。
/// </summary>
[Table("archive_site_tree")]
public class ArchiveSiteTreeNode
{
    [Key] public long Id { get; set; }
    /// <summary>上报该目录树的 Agent（保留以便多机/多站点定位数据来源）。</summary>
    [MaxLength(100)] public string? AgentId { get; set; }
    /// <summary>网站集绝对 URL（如 http://sp/sites/A）。</summary>
    [MaxLength(1000)] public string SiteUrl { get; set; } = string.Empty;
    /// <summary>网站集 server-relative 路径（如 /sites/A）。</summary>
    [MaxLength(1000)] public string? SitePath { get; set; }
    /// <summary>目录 server-relative 路径（如 /sites/A/Shared Documents/子目录）。</summary>
    [MaxLength(1000)] public string Path { get; set; } = string.Empty;
    /// <summary>父目录路径（网站集根下的第一层为站点路径本身）。</summary>
    [MaxLength(1000)] public string? ParentPath { get; set; }
    /// <summary>末级名称（树节点显示名）。</summary>
    [MaxLength(260)] public string Name { get; set; } = string.Empty;
    /// <summary>层级（网站集下的第一层为 1）。</summary>
    public int Depth { get; set; }
    /// <summary>该目录下的文件数：仅供"整目录归档"预估与护栏使用，**页面不展示**（用户明确要求去掉）。</summary>
    public int FileCount { get; set; }
    public DateTime UpdatedAt { get; set; }
}
