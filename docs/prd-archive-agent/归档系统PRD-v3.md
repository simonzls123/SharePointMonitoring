# SharePoint 归档系统 PRD v3（归档 Agent + 管理中心 + 只读在线打开）

| 项目 | 内容 |
|---|---|
| 版本 | v3（实施版，取代 V1.1 的部署模型与打开方式） |
| 日期 | 2026-09-19 |
| 适用组件 | Archive.Agent、Access.Collector（新增）、Archive.OnlineOpen（新增）、Monitoring.Api、Monitoring.Worker、Monitoring.Web、Monitoring DB、SharePoint 内容库、OOS |
| 基线文档 | `归档Agent多网站集多线程与心跳观测化PRD.md`（V1.1 并发/心跳基线）、`归档扫描与在线打开设计-v2.md`（决策与现场取证） |
| 现场环境 | SP 服务器兼中心 192.0.2.3（API:5000）；SQL Server 2019 192.0.2.6（WIN-SMGHT7N4VJE）；活动配置库 `SharePoint_Config_2016_1` |

---

## 1. 目标与范围

### 1.1 目标

1. 管理中心可配置"归档哪些文件夹、满足什么条件"，Agent 严格按中心下发执行；
2. 归档 Agent **每台服务器一个实例、进程内多线程**，多台服务器可同时处理同一或多个网站集；
3. 扫描走**内容库快速扫描**（快），归档执行前必须经 SOM **复核**（准），且**绝不归档 SharePoint 系统文件**；
4. 归档后文件仍可**在线打开**（SP 页面 / Office Web App 本地版）与 **WebDAV 打开**，且为**只读**；
5. 访问热度（近 N 天/月未访问、访问次数）作为归档条件，采集组件**独立部署**，不与监控/归档组件混装；
6. 全链路可观测、可审计、可回滚。

### 1.2 本期范围

- 管理中心：策略范围（Site/文档库/文件夹）、条件（大小上下限、修改/创建时间、访问热度、扩展名、排除路径）、调度窗口、保留与处置、自动归档开关；
- 扫描：FastScan（content DB）+ SOM 复核 + 系统路径硬排除（已实现）；
- 执行：多服务器 Agent、多线程、限速、SHA256 校验、占位、删源、幂等、失败重试；
- 访问采集：独立组件 `Access.Collector`（SPAudit + IIS）→ `doc_access_summary` → 策略条件；
- 打开：占位保原名 + 只读代理（HttpModule + WebDAV 写保护）+ 按需水合兜底；
- 还原：自助还原页、权限校验、批量还原；
- 运维：Agent/服务器/槽位/扫描/打开 的观测与告警。

### 1.3 明确不做

- 不做 SharePoint 版本历史归档（只归档当前已发布版本，`Level=1`）；
- 不做文件级分片并行复制（并发靠多任务）；
- 不改 SharePoint 内容库（**只读**，任何情况下不写内容库业务表）；
- 不做 OOS/WOPI 服务端改造（只做取文件路径的适配层）。

---

## 2. 术语与身份模型

| 术语 | 定义 |
|---|---|
| Agent | 一个 Windows 服务实例，**标识 = 服务器名**（`AgentId = MachineName`） |
| worker 槽 | Agent 进程内一个并发执行单元，身份 = `AgentId:Slot` |
| 站点绑定 | Agent 配置声明本机负责的网站集集合 `SiteUrls[]` |
| FastScan | 直读 content DB `AllDocs` 的快速发现扫描 |
| 复核 | 归档执行前由 SOM 校验状态（存在/未变/未签出/未锁/非 Record/权限） |
| 占位 | 归档后留在原位置、**保留原文件名与扩展名**的只读代理入口 |
| 只读代理 | WFE 上的 `Archive.OnlineOpen` 模块：对归档文件提供只读内容，拒绝一切写 |
| 访问热度 | 某文档最近一次被访问/浏览的时间与窗口内次数，来源 SPAudit / IIS |

身份规则：

1. `AgentId` 全农场唯一（默认机器名，可加后缀），同一网站集可被多台服务器 Agent 共同处理；
2. 任务归属网站集由 `archive_job.site_url` 决定，Agent 只能领取 `SiteUrls[]` 内的站点任务；
3. 所有心跳/claim/进度上报携带 `AgentId + machineName + agentVersion + siteUrl + slot`。

---

## 3. 总体架构

```
┌──────────────────── 管理中心 192.0.2.3:5000 ────────────────────┐
│ Monitoring.Web（管理界面）  Monitoring.Api（策略/任务/观测/打开入口）│
│ Monitoring.Worker（汇总：访问热度、扫描状态、到期处置）              │
└──────────┬────────────────────────────┬───────────────────────────┘
           │ 策略/任务（拉模式）          │ 访问汇总
           ▼                            ▼
┌─── 服务器 APP01（192.0.2.3）───┐  ┌── Access.Collector（独立）──┐
│ Archive.Agent  SiteUrls=[A,B]      │  │ SPAuditQuery + IIS 日志      │
│  worker1..N（多线程归档/还原）      │  │ → sp_view_access / iis_*     │
│  ├ FastScan（直读内容库，只读）     │  └──────────┬──────────────────┘
│  └ SOM 复核 + 归档执行              │             │
└──────────┬─────────────────────────┘             │
           │ 写归档文件 + Manifest                  ▼
           ▼                             SQL Server 192.0.2.6
   归档存储（本地/UNC/Azure）             ├ SharePoint_Config_2016_1
           ▲                             ├ WSS_Content_IncSyncSim(76.9GB)
           │ 只读读取                     ├ WSS_Content*
┌──────────┴──── WFE 侧新增 ───────────┐ └ SharePointMonitoring（监控库）
│ Archive.OnlineOpen（HttpModule）      │
│  GET/HEAD/Range → 归档内容（只读）     │
│  PUT/DELETE/MOVE/PROPPATCH/LOCK → 403 │
└───────────────────────────────────────┘
```

---

## 4. 功能需求

### R1 管理界面（策略与范围，P0）

**界面字段**（「归档与还原 → 策略」）：

| 分组 | 字段 | 说明 |
|---|---|---|
| 范围 | 网站集 `scopeSiteUrl` | 必填；从已接入站点选择，可多选（生成多条策略） |
| 范围 | 文档库 `scopeListUrl` / `scopeListId` | 可选，留空=整站；列表来自 FastScan 发现结果 |
| 范围 | 文件夹 `folderPath` | 可空；支持多值（每行一个）；提供"从扫描结果选文件夹"树形选择器 |
| 条件 | 最小/最大文件大小 `minFileSizeMb` / `maxFileSizeMb` | 最大值本期新增 |
| 条件 | 最后修改超过 N 天 `lastModifiedDays` | 已有 |
| 条件 | 创建超过 N 天 `createdDays` | 新增（实体与 UI 补齐） |
| 条件 | **最近 N 天未访问** `lastAccessDays` | 本期核心新增，见 R3 |
| 条件 | **从未访问** `neverAccessedOnly` | 显式开关；无访问记录的文件的处理方式 |
| 条件 | 窗口内访问次数上限 `maxAccessCountInWindow` + `accessWindowDays` | 默认窗口 365 天 |
| 条件 | 包含/排除扩展名 | 逗号分隔 |
| 排除 | 排除路径 `excludePaths` | 逗号/换行分隔；系统路径为硬排除，不可放开 |
| 排除 | 排除受保护 `excludeProtected` | 签出/锁定/Record/LegalHold/IRM/审批中，默认开 |
| 执行 | 审批 `requireApproval` / 自动归档 `autoArchive` | 自动归档隐含免审批 |
| 执行 | 执行窗口 `scheduleWindow`、单轮限额、限速 | 见 R6 |
| 保留 | `retentionDays`、`dispositionAction` | 已有 |
| 打开 | `placeholderMode`（ReadOnlyProxy/RecallOnly）、`onlineOpenEnabled` | 见 R8 |

**交互要求**

1. 保存前 dry-run：按当前条件对最近一次扫描结果预估命中文件数/容量，并可查看前 50 条示例；
2. 策略列表展示：命中数、已归档数、失败数、最近扫描时间、扫描状态；
3. 所有写操作进 `audit_log`（操作人、策略、变更前后）。

### R2 归档条件判定（P0）

判定顺序（任一不满足即非候选）：

1. **硬排除**：`SharePointSystemPathFilter`（已实现）——`_catalogs/_layouts/_vti_bin` 等系统目录、`Forms/*.aspx`、系统列表、`Attachments/<数字>/`、临时与锁文件，以及**结构性网页/模板扩展名**（`.aspx/.master/.ashx/.asmx/.svc/.webpart/.dwp/.stp/.wsp/.spfont`，删除即破坏站点结构，不因策略放开）；
2. **受保护排除**：签出/锁定/Record/LegalHold/IRM/审批中；
3. **排除路径**命中；
4. **近期修改/还原保护**：`modifiedUtc` 在 `recentModifyGuardDays`（默认 7 天）内；
5. **积极条件全部满足**（AND）：大小区间、修改时间、创建时间、扩展名、访问热度；
6. 至少命中一个积极条件，禁止"无条件全选"。

访问热度判定（窗口 `accessWindowDays`，默认 365）：

| 策略配置 | 判定 |
|---|---|
| `lastAccessDays = 365` | 最近一次访问（view 或 write）距今 ≥ 365 天；**无任何访问记录**时按 `neverAccessedOnly` 决定 |
| `neverAccessedOnly = true` | 仅归档完全没有访问记录的文件 |
| `maxAccessCountInWindow = 0` | 窗口内访问次数为 0 才归档 |

数据可信度：结果中标注 `accessDataSource`（Audit/IIS/None）与 `trustedSince`（审计开启日期或 IIS 最早日志日期）；若策略要求的窗口早于 `trustedSince`，界面显示"数据不足"告警且默认**不自动归档**。

### R3 访问数据独立采集组件 `Access.Collector`（P0）

**定位**：独立 Windows 服务，独立安装、独立配置、独立升级，不与 `Archive.Agent`、`Monitoring.Agent`、`Monitoring.SqlCollector` 混装（用户决策 A2）。

| 项 | 规格 |
|---|---|
| 数据源 1 | SharePoint 审计 `SPAuditQuery`（SOM）：需站点集已开启 View 审计；采集 View/Update/Delete/CheckOut/CheckIn 等 |
| 数据源 2 | IIS 日志：增量读取 W3SVC 日志（含 `PROPFIND/GET/PUT/LOCK` 等 WebDAV 方法） |
| 输出 | 上报中心 `/api/ingest/batch`（复用现有 ingest）：`sp_audit_event`、`sp_view_access`、`iis_request`、`iis_user_5min` |
| 游标 | 每站点/每日志文件持久化游标（本地 JSON + 中心水位双写），上报失败不推进 |
| 归一化 | `doc_location`/`uriStem` → `doc_url_norm`：去 query、去 fragment、URL 解码、统一小写、站点前缀对齐、去尾斜杠 |
| 汇总 | 中心 Worker 每 15 分钟归并出 `doc_access_summary`（见 §5.1） |
| 资源 | `MaxCpuPercent`、`MaxMemoryMb`、采集间隔、单轮最大行数（默认 5000） |
| 观测 | 管理界面「访问采集」页：每站点/每数据源最后成功时间、延迟、积压、错误 |

约束：审计 View 事件必须在**访问发生之前**开启才存在，因此 `trustedSince` 必须上报并在策略界面暴露，避免把"没有数据"误判为"没有访问"。

### R4 FastScan：内容库快速扫描（P0）

参考 `Insight.Agent.SourceScanner/IncrementalSyncSourceProcessor.ScanContentDb`（生产已验证）。

> **实测（2026-09-19，`WSS_Content_IncSyncSim`，站点 `sites/IncSyncSrcSite`，重复 3 轮数值一致）**：
> - raw = 904 行；Mover 版 SQL 过滤（`%/Forms` + `Lists.tp_Flags` 隐藏位）后 = 415 行（文件夹 23 + 文件 392）——`_catalogs/_cts/_private/_vti_pvt` 这类系统目录**已被隐藏列表位挡住**（早期判断曾按"仅 Forms 过滤"的样本误读为没挡住，此处已纠正）；
> - 本实现额外加的 SQL 系统路径前置过滤（`%/[_]%`、`[_]%`、`~$%`）在该数据集上**减少 0 行**，属冗余防御（其他农场若系统列表未置隐藏位仍可能生效）；
> - 真正新增的保护是**结构性网页硬排除**：392 个文件中 2 个 `.aspx`（`SitePages/主页.aspx`、`SitePages/如何使用此库.aspx`，即站点首页与帮助页）会被 Mover 版 SQL 放行，归档删源会直接破坏站点；加规则后最终候选 = 390 个文件；
> - 单轮耗时 113~148 ms；核对内容：`AllDocs` 全库 647,899 行。
> 因此本 PRD 要求：SQL 层做粗过滤（含系统路径前置过滤，防御性），**结果集必须再跑一次 `SharePointSystemPathFilter`**（语义权威），两者是"减少行数 + 保证语义"的双保险。

```sql
SELECT DirName, LeafName, Type, TimeLastModified, Size, Level, TimeCreated, DoclibRowId
FROM AllDocs a WITH(NOLOCK)
WHERE SiteId = @SiteId AND WebId = @WebId
  AND DeleteTransactionId = 0x
  AND Level = 1
  AND DirName >= @Root AND DirName < @RootNext
  AND DirName NOT LIKE '%/Forms'
  AND a.ListId IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM dbo.Lists l WITH(NOLOCK)
                  WHERE l.tp_ID = a.ListId AND (l.tp_Flags & 0x0000000000000100) <> 0)
ORDER BY DirName, LeafName, Level
```

要求：

1. 连接串由 SOM 解析一次（`SPSite.ContentDatabase`）或从配置库读取；**只读账号（`db_datareader`），优先只读副本**；
2. 一次有序流式读取，**禁止 keyset 分页**（会让索引 seek 失效）；批大小 290，`CommandTimeout=600`；
3. 断点：按 `(DirName, LeafName)` 前缀推进，落 `archive_scan_state`（已有表）；
4. `Type`：0=文件、1=文件夹、2=文档集；`Level=1` 只取已发布版本；
5. Author/Editor 与权限**不在 FastScan 内取**，交由 SOM 复核阶段补充（避免扫百万行列集表）；
6. 结果写入 `archive_scan_item`，不直接建任务。

### R5 SOM 复核与归档执行（P0）

对每个 FastScan 命中的候选，Agent 在执行前用 SOM 复核：

1. 文件存在且 `Length`/`ModifiedUtc` 与扫描快照一致（不一致 → `ChangedSinceScan`，跳过等下轮）；
2. `CheckOutType=None`、`LockType=None`；
3. 非 Record / LegalHold / IRM / 审批中；
4. 再次执行系统路径过滤（双保险），命中即拒绝并告警；
5. 通过 → 流式读取 + 边读边算 SHA256 → staging → 提交 → 复读校验 → 建占位 → 删源；
6. 任一步失败：**不删源**、写 `archive_event`、按 `MaxRetry` 重试。

执行器沿用 `ArchiveJobRunner`（已具备幂等、SIS 去重、限速、进度续租）。

### R6 多服务器 Agent 与资源治理（P0）

| 配置项 | 默认 | 说明 |
|---|---|---|
| `AgentId` | 机器名 | 建议 `APP01` |
| `SiteUrls[]` | 必填 | 本机负责的网站集；同站点可多机 |
| `WorkerSlots` | 2 | 进程内并发槽，建议 2~4 |
| `MaxConcurrentJobs` | = WorkerSlots | 进程级任务并发上限 |
| `MaxBytesPerSecond` | 0（不限） | 进程级限速，槽间均分 |
| `BufferSize` | 1 MB | 每槽读写缓冲 |
| `HeartbeatIntervalSeconds` | 5 | 心跳携带机器名/版本/槽状态 |
| `WorkerLeaseSeconds` | 60 | 槽租约，超时判"心跳中断" |
| `LeaseSeconds` | 300 | 任务租约，进度自动顺延 |
| `ExecutionWindow` | 22:00-06:00 | 执行窗口，中心策略可覆盖 |
| `MaxBatchFilesPerRun` | 5000 | 单轮归档文件数上限 |
| `MaxBatchBytesPerRun` | 500 GB | 单轮归档容量上限 |
| `MaxRunMinutes` | 480 | 单轮最长运行时长 |

要求：

1. 每槽独立 `SPSite/SPWeb` 上下文与独立 gateway 实例（SOM 非线程安全）；
2. `UPDLOCK/READPAST` 原子领取 + `claim_version`，跨服务器不重复执行；
3. 观测按"服务器 → 网站集 → 槽位"三级展示；
4. 扫描并行度 `ScanParallelism`（每站点一个扫描任务，上限 8），扫描与归档可同时进行；
5. 一机一实例（不允许同机多 Agent），扩容加服务器。

### R7 归档存储（P0/P1）

| 项 | 要求 |
|---|---|
| 后端 | Local/UNC（P0）、Azure Blob（P1） |
| 路径 | `<root>/<bucket>/<archiveId>/…`，`bucket = SHA256(archiveId)` 前 4 字节（跨服务器并发写不冲突） |
| 加密 | AES-256 静态加密（`Archive:EncryptionKey`）；**Agent 与中心必须用同一密钥与同一装饰器**（现状缺口，必须修） |
| 去重 | 同 SHA256 内容只存一份（`archive_content_ref`，已有） |
| 校验 | 提交后复读校验 SHA256（可配置关闭） |
| Manifest | 每次归档写 JSON Manifest（站点/URL/大小/SHA256/时间/策略/操作人） |

### R8 占位与只读在线打开（P0，本期最大变更）

**占位形态**：归档后源位置保留**同名同扩展名**的占位文件（不再使用 `.url`），内容为一小段说明文本；归档真实内容由只读代理提供。

**只读代理 `Archive.OnlineOpen`**（部署在 WFE，HttpModule 形态，可打包为 wsp 统一部署）：

| 请求 | 行为 |
|---|---|
| `GET`/`HEAD` 命中归档路径 | 从归档存储流式返回**真实内容**；`Content-Length`=真实大小；支持 `Range`；`Content-Disposition: inline`；`ETag=SHA256` |
| `OPTIONS` | 返回 `DAV: 1,2`，**不声明 `LOCK`** |
| `PUT`/`POST`/`DELETE`/`MOVE`/`COPY`/`PROPPATCH`/`MKCOL`/`LOCK`/`UNLOCK` | `403 Forbidden` + `X-Archive-ReadOnly: 1` |
| `PROPFIND` | 返回条目并标记只读；`getlastmodified`=归档时间；`getcontentlength` v1 允许为占位大小（已知限制，v2 重写 XML） |
| `/_layouts/15/download.aspx?SourceUrl=…` | 同 GET |
| `/_api/web/GetFileByServerRelativeUrl('…')/$value` | 同 GET |
| `/_vti_bin/wopi.ashx/files/...`（OOS 取文件） | 同 GET（OOS 兼容性为验证项 V1） |

鉴权与授权：拒绝匿名，要求 Windows/AD 身份；调用 `UserCanReadArchiveAsync` 校验用户对**原文档库**的权限；所有打开与写拒绝写 `archive_open_audit`。

降级链（按顺序尝试）：

1. **只读代理**（主方案：零拷贝、秒开、真只读）；
2. **按需水合**：代理不可用时，打开入口提示"正在取回…"，后台还原到原位置并置只读，用户随后正常打开；
3. **只读下载**：`/api/archive/open/{archiveId}/{name}`（已有，需改为 inline + Range + HEAD）。

验证项（不通过则自动降级，不阻塞交付）：

| 编号 | 验证项 | 不通过时 |
|---|---|---|
| V1 | OOS（本地 Office Web App）能否经 `wopi.ashx` 取到代理内容并只读渲染 | 降级 2/3，SP 页面提供"只读下载"入口 |
| V2 | WebDAV 客户端（MiniRedir）打开是否正常、写是否被正确拒绝 | 降级 2 |
| V3 | Office 桌面从只读位置打开是否不产生锁/临时文件回写 | 限定受控客户端 |
| V4 | 代理直读归档存储的并发压力与缓存需求 | 增加边缘缓存（最近 N GB） |

### R9 还原（P0）

沿用现有能力：原路径空闲→原位还原；冲突→`Rename/Overwrite/Fail`；还原后删除/更新占位、更新状态、写审计；支持批量还原与"还原后自动重新归档"开关。

### R10 观测与运维（P0）

1. **服务器矩阵**：服务器名、Agent 版本、绑定站点、槽位状态、心跳新鲜度、吞吐、失败数；
2. **扫描观测**：每站点 FastScan 进度（已扫描/已命中/水位/耗时）、复核通过率、`ChangedSinceScan` 计数；
3. **访问采集观测**：`Access.Collector` 各数据源健康度、`trustedSince`、覆盖率；
4. **打开观测**：打开成功/权限拒绝/匿名拒绝/写尝试次数与 Top 文档；
5. **告警**：心跳中断、扫描停滞、复核失败率超阈、归档失败率超阈、存储不可用、打开错误率超阈。

### R11 权限与安全（P0）

1. Agent 使用**独立低权账号**（仅目标站点/库所需权限），不使用 Farm Admin；
2. FastScan 使用**只读账号**（`db_datareader`），优先只读副本；**禁止使用 sa**（现状部署使用了 sa，必须替换）；
3. 归档存储仅允许 Agent 服务账号与备份管理员访问，普通用户不可见存储路径；
4. 打开/还原必须校验用户当前对原库权限，不得仅凭 `archiveId`；
5. Manifest 中账号/路径按敏感数据处理，前端不展示存储路径；
6. 归档/删源/还原/打开/配置变更全部写审计（保留期默认 3 年）。

### R12 合规与保留（P1）

保留期到期 → 处置流程（`None/Delete`）；LegalHold 优先于到期；处置需人工/审批确认，动作不可逆，写审计并保留 Manifest 摘要 10 年。

### R13 文档（P0）

交付：①《部署手册（多服务器 Agent + Access.Collector + OnlineOpen）》②《运维排障手册》③《权限与审计清单》④《接口说明》⑤《验收测试报告模板》。

---

## 5. 详细设计

### 5.1 数据模型

**archive_policy 新增列**

```sql
ALTER TABLE [archive_policy] ADD
    [max_file_size_mb]        int            NULL,
    [created_days]            int            NULL,
    [access_window_days]      int            NULL,
    [max_access_count_window] int            NULL,
    [never_accessed_only]     bit            NOT NULL CONSTRAINT df_ap_never DEFAULT(0),
    [scope_list_url]          nvarchar(1000) NULL,
    [schedule_window]         nvarchar(50)   NULL,
    [placeholder_mode]        nvarchar(30)   NULL CONSTRAINT df_ap_ph DEFAULT('ReadOnlyProxy'),
    [online_open_enabled]     bit            NOT NULL CONSTRAINT df_ap_open DEFAULT(1);
```

**archive_scan_item（FastScan 结果，与 archive_item 分离）**

```sql
CREATE TABLE [archive_scan_item] (
    [id]            bigint IDENTITY PRIMARY KEY,
    [run_id]        uniqueidentifier NOT NULL,
    [policy_id]     bigint           NOT NULL,
    [site_url]      nvarchar(500)    NOT NULL,
    [web_id]        uniqueidentifier NOT NULL,
    [list_id]       uniqueidentifier NULL,
    [dir_name]      nvarchar(2000)   NULL,
    [leaf_name]     nvarchar(260)    NOT NULL,
    [full_url_norm] nvarchar(2000)   NOT NULL,
    [file_length]   bigint           NOT NULL,
    [modified_utc]  datetime2        NULL,
    [created_utc]   datetime2        NULL,
    [hit_reason]    nvarchar(500)    NULL,
    [review_status] nvarchar(30)     NOT NULL CONSTRAINT df_asi_st DEFAULT('Pending'),
    [review_error]  nvarchar(500)    NULL,
    [created_at]    datetime2        NOT NULL
);
CREATE UNIQUE INDEX [ux_archive_scan_item] ON [archive_scan_item] ([run_id],[full_url_norm]);
CREATE INDEX [ix_archive_scan_item_status] ON [archive_scan_item] ([policy_id],[review_status]);
```

**doc_access_summary（访问热度汇总）**

```sql
CREATE TABLE [doc_access_summary] (
    [id]                bigint IDENTITY PRIMARY KEY,
    [site_url]          nvarchar(500)  NOT NULL,
    [doc_url_norm]      nvarchar(2000) NOT NULL,
    [last_access_utc]   datetime2      NULL,
    [last_view_utc]     datetime2      NULL,
    [last_write_utc]    datetime2      NULL,
    [access_count_30d]  int            NOT NULL DEFAULT 0,
    [access_count_180d] int            NOT NULL DEFAULT 0,
    [access_count_365d] int            NOT NULL DEFAULT 0,
    [sources]           nvarchar(50)   NULL,
    [updated_at]        datetime2      NOT NULL
);
CREATE UNIQUE INDEX [ux_doc_access_summary] ON [doc_access_summary] ([doc_url_norm]);
CREATE INDEX [ix_doc_access_summary_last] ON [doc_access_summary] ([site_url],[last_access_utc]);
```

**access_collector_state（采集水位与可信起点）**

```sql
CREATE TABLE [access_collector_state] (
    [id]                bigint IDENTITY PRIMARY KEY,
    [collector_id]      nvarchar(100)  NOT NULL,
    [site_url]          nvarchar(500)  NULL,
    [source]            nvarchar(20)   NOT NULL,
    [watermark_utc]     datetime2      NULL,
    [trusted_since_utc] datetime2      NULL,
    [last_ok_utc]       datetime2      NULL,
    [last_error]        nvarchar(1000) NULL,
    CONSTRAINT [uq_access_collector_state] UNIQUE ([collector_id],[site_url],[source])
);
```

**archive_open_audit（打开与写拒绝审计）**

```sql
CREATE TABLE [archive_open_audit] (
    [id]           bigint IDENTITY PRIMARY KEY,
    [archive_id]   nvarchar(64)   NOT NULL,
    [actor]        nvarchar(200)  NULL,
    [client_ip]    nvarchar(64)   NULL,
    [method]       nvarchar(20)   NOT NULL,
    [result]       nvarchar(30)   NOT NULL,
    [user_agent]   nvarchar(500)  NULL,
    [occurred_utc] datetime2      NOT NULL
);
CREATE INDEX [ix_archive_open_audit_archive] ON [archive_open_audit] ([archive_id],[occurred_utc]);
```

**server_node / archive_agent_worker 扩展**

```sql
ALTER TABLE [server_node] ADD [machine_name] nvarchar(200) NULL, [agent_role] nvarchar(50) NULL;
ALTER TABLE [archive_agent_worker] ADD [machine_name] nvarchar(200) NULL, [agent_version] nvarchar(50) NULL;
```

### 5.2 API 契约（新增/变更）

| 方法 | 路径 | 说明 |
|---|---|---|
| POST | `/api/archive/agent/jobs/claim` | 请求新增 `siteUrls[]`（兼容单值）；响应含 `storageRoot/storageBackend/shortcutMode/openUrlBase` |
| POST | `/api/archive/agent/heartbeat` | 新增 `machineName`、`agentVersion`、`scans[]`（站点/进度/水位） |
| POST | `/api/archive/agent/scan/fast` | 上报 FastScan 结果批次（`runId` + 行数组） |
| POST | `/api/archive/agent/scan/review` | 上报 SOM 复核结果（`Verified/Rejected` + 原因） |
| GET | `/api/archive/policies/{id}/dry-run` | 预估命中（文件数/容量/前 50 条示例） |
| GET | `/api/archive/access/summary?archiveId=` | 查询文档访问热度与可信度 |
| GET | `/api/archive/access/collector-health` | 采集组件健康度 |
| POST | `/api/archive/items/{archiveId}/open-ticket` | 生成一次性只读打开票据（降级/水合用） |
| GET | `/api/archive/open/{archiveId}/{fileName?}` | 改为 inline + Range + HEAD |
| GET | `/api/archive/open-audit` | 打开审计查询 |

FastScan 上报示例：

```json
{
  "runId": "3f2b0000-0000-0000-0000-000000000001",
  "agentId": "APP01",
  "siteUrl": "http://sp2019/sites/A",
  "policyId": 12,
  "watermark": { "dirName": "sites/A/Shared Documents/x", "leafName": "a.zip" },
  "items": [
    {
      "dirName": "sites/A/Shared Documents",
      "leafName": "a.zip",
      "type": 0,
      "length": 62914560,
      "modifiedUtc": "2024-03-02T09:12:00Z",
      "createdUtc": "2022-01-01T00:00:00Z"
    }
  ]
}
```

### 5.3 Agent 配置样例

```json
{
  "AgentId": "APP01",
  "MachineName": "APP01.insight.com",
  "Version": "3.0.0",
  "SiteUrls": ["http://sp2019/sites/A", "http://sp2019/sites/B"],
  "CenterBaseUrl": "http://192.0.2.3:5000",
  "Token": "<管理员签发>",
  "FarmId": "SP2019-FARM-01",
  "WorkerSlots": 4,
  "MaxConcurrentJobs": 4,
  "MaxBytesPerSecond": 52428800,
  "BufferSize": 1048576,
  "HeartbeatIntervalSeconds": 5,
  "WorkerLeaseSeconds": 60,
  "LeaseSeconds": 300,
  "ExecutionWindow": "22:00-06:00",
  "FastScan": {
    "Enabled": true,
    "BatchSize": 290,
    "CommandTimeoutSeconds": 600,
    "ContentDbReadOnlyReplica": true
  }
}
```

### 5.4 内容库连接串解析（SOM-free，已实测）

FastScan 不需要 SOM 也能拿到内容库。三步链路（全部实测，192.0.2.6）：

```sql
-- 1) 配置库：站点路径 → 内容库名
SELECT o.[Name] FROM dbo.SiteMap sm JOIN dbo.Objects o ON o.[Id] = sm.[DatabaseId]
WHERE sm.[Path] = '/sites/IncSyncSrcSite' AND sm.[DeleteTransactionId] = 0x;

-- 2) 内容库：根 Web 定位站点（注意：该库 dbo.Sites.FullUrl 为空，站点 URL 在 Webs 上）
SELECT w.[SiteId], w.[Id] AS RootWebId, w.[FullUrl], s.[AuditFlags]
FROM dbo.Webs w LEFT JOIN dbo.Sites s ON s.[Id] = w.[SiteId]
WHERE w.[ParentWebId] IS NULL AND w.[DeleteTransactionId] = 0x AND w.[FullUrl] = 'sites/IncSyncSrcSite';
```

- 实测（重复 3 轮）：`/sites/IncSyncSrcSite → DatabaseId=a935fc02-… → WSS_Content_IncSyncSim`，单轮 0~9 ms；第二步单轮 0~13 ms；`SiteMap` 46 行、根 Web 数 = 站点数 = 45；
- 两个已踩过的坑：① `SiteMap.Path` **带前导斜杠**（`/sites/x`），不带斜杠查不到；② `dbo.Sites.FullUrl` 在该库为空，必须用 `Webs`（`ParentWebId IS NULL`）定位，否则一条都查不到；
- 该库 `Sites.AuditFlags` 返回 NULL → 站点未开启审计，按 §R3 必须对外暴露 `trustedSince` 不可信，禁止自动归档"未访问"类策略；
- 因此 FastScan 有两条等效路径：① 纯 SQL（配置库解析 + AllDocs 扫描，不依赖农场代码，Agent 不必是 WFE 角色）；② SOM 解析（`SPSite.ContentDatabase`，Mover 版做法）。
  生产建议优先 ①；**复核阶段（签出/锁定/Record/权限）仍需 SOM 上下文**，这是本 PRD R5 的核心约束。

### 5.5 打开代理部署形态

| 形态 | 适用 | 说明 |
|---|---|---|
| HttpModule（推荐） | 全部 WFE | web.config 注册；覆盖 SP 页面、download.aspx、API、WebDAV |
| IIS 反向代理/URL Rewrite | 仅需覆盖 GET | 简单但无法拦 WebDAV 写 |
| SharePoint 解决方案包（wsp） | 农场级统一部署 | 便于批量 WFE 安装与回滚 |

只读保证原则：**能拿到内容的路径全部只读返回；能改内容的动词全部 403**，并记录写拒绝审计。

---

## 6. 非功能需求

| 维度 | 指标 |
|---|---|
| 扫描性能 | 单站点 50 万文件 FastScan 首轮 ≤ 15 分钟；增量 ≤ 2 分钟 |
| 归档吞吐 | 单机 4 槽，千兆网络 ≥ 200 MB/s（受限速与存储约束）；1 GB 文件 ≤ 10 s |
| 复核开销 | 每文件 SOM 复核 ≤ 50 ms（含权限判定缓存） |
| 打开延迟 | 只读代理首字节 ≤ 2 s（≤100 MB，本地/UNC 存储） |
| 中心负载 | 100 台 Agent × 4 槽：心跳/claim QPS ≤ 30，P95 ≤ 100 ms |
| 可靠性 | 任务幂等、崩溃可重领、任一阶段失败不删源 |
| 容量 | 支持 1000 万级 `archive_item`；claim/汇总/扫描查询全部走覆盖索引 |
| 安全 | 只读账号 + 最小权限；全程审计；无明文凭据入库 |

---

## 7. 验收标准

环境素材：SP 服务器 192.0.2.3、SQL 192.0.2.6、内容库 `WSS_Content_IncSyncSim`（76.9 GB）、监控库 `SharePointMonitoring`。

| # | 验收项 | 通过标准 |
|---|---|---|
| A1 | 按文件夹归档 | 策略可指定文件夹（含树选择器）；dry-run 命中数与实际扫描一致 |
| A2 | 条件组合 | 大小上下限/修改/创建/扩展名/排除路径组合命中符合预期（含反例） |
| A3 | 访问热度条件 | "近 365 天未访问"命中集合与 `doc_access_summary` 一致；无数据文件按开关处理 |
| A4 | 访问数据可信度 | 窗口早于 `trustedSince` 时界面告警且不自动归档 |
| A5 | FastScan 正确性 | 与 SOM 全量枚举结果对比，文件集合差异 = 0（系统路径除外） |
| A6 | FastScan 性能 | 76.9 GB 内容库首轮 ≤ 15 分钟，增量 ≤ 2 分钟，无内容库锁等待 |
| A7 | 系统文件硬排除 | 系统路径在任何条件下都不产生候选（现有 32 个测试全通过） |
| A8 | SOM 复核 | 签出/锁定/Record/IRM 文件全部被拒绝并留痕；`ChangedSinceScan` 不删源 |
| A9 | 多服务器并行 | 2 台服务器 Agent 同站点并发，零重复执行（`archive_event` 每任务仅一次） |
| A10 | 多线程 | 单机 4 槽 4 任务同时推进，进度与吞吐可见 |
| A11 | 心跳中断 | kill Agent → 60 s 内显示"心跳中断"，任务租约到期后被其他 Agent 重领 |
| A12 | 归档完整性 | 抽样 1000 文件，归档 SHA256 与源一致，失败率 0 |
| A13 | 占位形态 | 归档后原位置显示**原名同扩展名**占位（不再是 `.url`） |
| A14 | WebDAV 只读打开 | 映射网络位置可打开归档文件并读到真实内容；写入返回只读错误 |
| A15 | SP 页面打开 | 文档库中点击归档文件可在线打开（OOS 渲染或降级只读下载），不是"下载空文件" |
| A16 | 打开权限 | 无原库权限用户打开返回 403 并留审计 |
| A17 | 还原 | 原位/改名/批量还原成功；还原后占位删除，状态与审计正确 |
| A18 | 幂等 | 重复扫描/重复任务不产生第二份归档 |
| A19 | 观测 | 服务器矩阵、扫描进度、采集健康度、打开统计可视且 5 s 自刷新 |
| A20 | 审计 | 归档/删源/还原/打开/配置变更均可在审计页检索 |
| A21 | 安全 | 全程无 sa / Farm Admin 使用；无明文凭据写库 |
| A22 | 回滚 | 关闭策略并停 Agent 后不影响 SP 正常使用；可回退旧版 Agent |

---

## 8. 实施计划

| 里程碑 | 内容 | 交付物 | 依赖 |
|---|---|---|---|
| M1 | Agent 一机一进程 + `SiteUrls[]` + 心跳机器名/版本 + 三级观测 | Agent 改造、中心接口、界面 | 无 |
| M2 | FastScan（DB 只读）+ `archive_scan_item` + SOM 复核闸 | 扫描模块、迁移脚本、对比测试 | M1、只读账号 |
| M3 | `Access.Collector` 独立组件 + `doc_access_summary` + 策略条件接线 | 新组件、汇总作业、UI 字段 | 站点开启审计 |
| M4 | 占位保原名 + 只读代理（HttpModule）+ WebDAV 只读写保护 + 打开审计 | OnlineOpen 模块、部署包 | M1 |
| M5 | OOS/WOPI 兼容实测与降级链（水合/只读下载） | 验证报告、降级实现 | M4 |
| M6 | 端到端验收（A1~A22）+ 文档五件套 | 验收报告、部署与运维手册 | M1~M5 |

---

## 9. 风险与回滚

| 风险 | 影响 | 缓解 |
|---|---|---|
| 直读内容库不受 Microsoft 支持 | 故障时无厂商支持 | 只读副本 + 只读账号 + 夜间窗口；保留 SOM 扫描开关一键回退 |
| 只读副本延迟 | 新文件晚发现 | 安全方向（晚归档优于误归档）；水位按副本时间推进 |
| OOS 无法经 `wopi.ashx` 取代理内容 | SP 页面无法在线打开 | 自动降级：按需水合 / 只读下载（V1） |
| WebDAV 写保护不彻底 | 用户误改归档文件 | 403 + 审计；必要时对占位项在文档库层面设只读权限 |
| 代理读取归档存储造成压力 | 存储 IO 抖动 | 限流 + 边缘缓存 + 只读副本存储 |
| 审计未预先开启 | 访问条件不可信 | 显式暴露 `trustedSince`；数据不足时禁止自动归档 |
| 共享存储并发写 | 文件冲突 | archiveId 分桶 + 同目录 rename 提交 + 失败重试 |

回滚：停 `Access.Collector` → 访问条件失效但不影响既有策略；禁用只读代理 → 打开降级；Agent 回退旧版二进制 → 恢复全局池领取；`archive_scan_item`/`doc_access_summary` 为增量表，可保留。

---

## 10. 未决与验证项

1. `WSS_Content_IncSyncSim` 直读的 IO 压测（农场侧执行，M2 前置）；
2. OOS 版本与 WOPI 行为（V1）、WebDAV 客户端兼容性（V2）、Office 只读行为（V3）；
3. 生产只读账号开通流程与密码轮换（当前测试环境使用 sa，必须替换）；
4. 归档存储最终形态（本机 D: / UNC / Azure Blob 分层）由容量与备份策略决定。
