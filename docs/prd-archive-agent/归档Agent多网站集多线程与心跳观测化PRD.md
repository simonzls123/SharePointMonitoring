# 归档 Agent 多网站集多线程与心跳观测化 PRD（V1.1）

| 项目 | 内容 |
|---|---|
| 文档版本 | V1.1 |
| 文档状态 | 实施完成（本地环境）：M1~M4 代码与本地验收落地（2026-08-11，312 测试 + 3 网站集本地端到端 A2/A4 PASS + A3/A4/A6/A13/A14 实测）；**待环境项**：A9 50 万库首扫、A13 100 万行 P95 压测、M5 远程心跳（本机防火墙需管理员放行）、A3 浏览器实测、A6 旧版二进制混跑——见 §11 达成表与 §13 风险 |
| 日期 | 2026-08-11 |
| 适用组件 | Archive.Agent、Archive.Core、Monitoring.Api（ArchiveService）、Monitoring.Worker（ArchiveCandidateScanJob）、Monitoring DB、Monitoring.Web（Archive.vue） |
| 目标 | 归档 Agent 支持"每网站集一个独立 Agent 进程 + 进程内多线程"，提供任务级心跳与进度、前端可观测；大文档库下**边扫描边归档（流式）** + 全量/增量水位扫描 |
| V1.1 变更 | 新增：边扫描边归档流式流程（R7 重写）、全量+增量水位扫描、任务锁与幂等（R9）、大库索引设计（R10）、扫描状态表与验收项 |
| 参考实现 | `D:\code\spmove\smic.sharepoint.mover`（JobWorkerHeartbeat 心跳/租约模型、多 worker 原子领取、前端 5s 轮询观测） |
| 现状基线 | 归档 Agent 已具备：中心下发任务 + Agent 轮询领取（拉模式）、agent 级心跳（`server_node`）、任务级进度（`archive_job.bytes_processed`）、乐观并发令牌（`claim_version`） |

---

## 1. 背景与现状痛点

当前归档 Agent（`src/Archive.Agent/AgentWorker.cs`）能力：

1. **全局任务池，无网站集维度**：`ClaimJobAsync`（`src/Monitoring.Api/Services/ArchiveService.cs:365-423`）从全局 `archive_job` 池取前 10 条候选，任何 Agent 都能领走任意网站集的任务，无法保证"每个网站集有专属 Agent 同时扫描归档"。
2. **并发粒度粗**：单个 Agent 进程只有一个全局 `WorkerSlots`（`archiveagent.config.json`，默认 1），且与网站集无绑定关系；前端无法区分"哪个网站集的哪些任务正在并发跑"。
3. **心跳只到 Agent 级**：`POST /api/archive/agent/heartbeat` 只更新 `server_node.last_heartbeat`（Agent 进程活着即 Online），**任务/worker 级心跳缺失**——进程活着但某个 worker 槽卡死、或任务长时间无进度时，前端无感知。
4. **前端无任务进度观测**：`archive_job.bytes_processed` 有存储、有查询接口，但 `web/src/pages/Archive.vue` 无自动轮询、无进度条、无心跳图，只能手动刷新看结果状态。
5. **扫描为顺序执行**：`ArchiveCandidateScanner.ScanEachAsync`（`src/Archive.Core/Scan/ArchiveCandidateScanner.cs:29-57`）顺序遍历所有站点，多网站集时单站点慢会拖累全部。
6. **扫描与归档是两阶段，大库体验差**：现状流程 = 扫描生成候选（`archive_item`）→ 审批 → 建任务（`archive_job`）→ Agent 领取执行。超大文档库（百万级文件）首次扫描可能数小时，**扫描完成前没有任何任务可归档**，Agent 多线程闲置；且全量候选清单会造成 `archive_item`/`archive_job` 行数爆炸。
7. **领取锁与索引不足以支撑大库并发**：`ClaimJobAsync` 候选查询无 `site_url`/`status` 覆盖索引（大表全表扫描）；多 worker 高竞争下依赖乐观令牌冲突重试（`DbUpdateConcurrencyException` → `ReloadAsync`，`ArchiveService.cs:415-420`），无原子领取（UPDLOCK/READPAST），存在无效重试与锁竞争放大。

**参考（smic.sharepoint.mover）可吸收的点**：

| 参考实现 | 说明 |
|---|---|
| 任务级心跳落库（`JobWorkerHeartbeat`） | worker 身份 = `MachineName:PID:slot`，心跳 ≥5s 一次，租约过期判死，前端译为"心跳中断" |
| 多 worker 原子领取 | 每进程 N 个 `Task.Run` worker，各自 `AcquireWorkerLease` + 原子 `ClaimItem`（SQL 锁），互不重复领取 |
| 吞吐上报 | `ItemsPerSecond` 等增量计数，前端展示实时吞吐 |
| 前端 5s 轮询 | `setInterval` 5s 拉聚合视图，展示"最后心跳"、worker 明细、stale 状态 |

## 2. 目标、范围与非目标

### 2.1 必须达到

- **每网站集一个独立 Agent 进程**：至少配置 3 个网站集，每个网站集有专属 Agent 进程，同时扫描与归档互不阻塞；任务只能被绑定该网站集的 Agent 领取。
- **进程内多线程加速**：单个 Agent 进程可按配置启动多个 worker 槽（推荐 2~4），并发执行本网站集多个归档/还原任务。
- **任务级心跳**：每个 worker 槽独立上报心跳（Agent + SiteUrl + Slot 维度），租约过期判为"心跳中断"，前端可见。
- **前端观测**：在现有 `Archive.vue` 增加"任务监控"观测区，5s 自动轮询，展示每网站集 Agent 状态、worker 明细、当前任务、进度条、吞吐、心跳中断告警。
- **边扫描边归档（流式）**：扫描到一批文件立即入队创建归档任务，Agent 多线程立刻领取执行——大库首次扫描不需要等完就有任务在跑，扫描与归档流水线并行。
- **全量+增量水位扫描**：首次全量扫描建水位，后续轮次只扫水位之后新增/变更的文件，避免每轮全库遍历。
- **任务锁与幂等**：多 worker/多 Agent 并发领取用 SQL 原子领取（`UPDLOCK, READPAST`）+ `claim_version` 乐观令牌兜底，同一文件绝不重复建任务/重复执行。
- **大库查询性能**：claim、幂等去重、监控查询全部有覆盖索引，百万级 `archive_job` 行下无全表扫描；索引维护可在线执行。

### 2.2 本版本范围

- Archive.Agent 配置模型（新增 `SiteUrl` 绑定）与 worker 心跳上报；
- Archive.Core 多线程执行验证与吞吐统计；
- Monitoring.Api：claim 按网站集路由、心跳协议扩展、聚合监控接口；
- Monitoring.Worker：扫描改为按网站集并行的**边扫描边入队**流水线（含全量/增量水位、批次限额、断点续扫）；
- Monitoring.Web：`Archive.vue` 任务监控观测区（含扫描状态与积压展示）；
- Monitoring DB：worker 心跳表、扫描水位表、`archive_job` 幂等与索引进化（`sql/` 升级脚本）；
- 任务锁改造：claim 原子领取 + 幂等去重（`Monitoring.Api` + `Archive.Core` 扫描器）。

### 2.3 非目标

- 不做 SignalR/WebSocket 推送（沿用轮询，与现有架构一致）；
- 不做任务级断点续传/失败任务自动迁移到其他网站集 Agent（沿用现有租约过期重领机制）；
- 不改归档存储"单一真相源"（存储仍由中心配置页统一下发）；
- 不做每文件分片多线程复制（单任务仍为单线程流式拷贝，并发靠多任务并行实现）；
- 不做 Agent 自动发现网站集（网站集归属由配置文件显式声明）；
- **不再保留审批环节**：流式模式下扫描到即入队归档，`archive_policy.require_approval` 不再拦截（字段保留兼容、语义改为"仅记录"）；
- 不做扫描-归档去重之外的历史任务清理（积压任务由管理员手动清理）。

## 3. 术语与身份

| 名称 | 定义 |
|---|---|
| `siteUrl` | 网站集 URL，Agent 与任务的归属维度。Agent 配置文件显式绑定一个网站集 |
| Agent 进程 | 一个 Windows Service 实例 = 一个网站集的专属归档执行者 |
| worker 槽 | Agent 进程内的一个并发执行单元（`Task.Run`），身份 = `AgentId:SiteUrl:Slot` |
| agent 级心跳 | 进程存活心跳，写 `server_node`（现状保留） |
| worker 级心跳 | 槽位存活+任务心跳，写新表 `archive_agent_worker`（本 PRD 新增） |
| 心跳中断（Stale） | 租约过期（`LeaseExpiresAt < now`）且状态仍为 Running 的 worker/agent，前端展示为"心跳中断" |
| 吞吐 | `bytes/s`，由中心端按两次进度上报的差值/时间差计算 |
| 扫描水位（watermark） | 每策略的增量扫描游标（`modified_time` 或 SOM 分页 token），只扫水位之后的新增/变更文件 |
| 扫描批次 | 扫描器一轮内入队的任务批量（默认 500 条），控制任务积压与扫描-归档节奏 |
| 幂等键 | 同一文件唯一身份 `(site_url, original_url)` + `file_length`/`modified_time` 未变 → 不重复建任务 |

身份绑定规则：

1. 一个 Agent 进程只绑定一个 `siteUrl`（配置文件 `SiteUrl` 必填）。
2. 一个网站集可被多个 Agent 进程绑定（冗余/扩容），claim 按 `siteUrl` 匹配。
3. 任务归属网站集 = `archive_item.site_url`（创建任务时写入，`archive_job` 冗余 `site_url` 列）。
4. Agent 心跳上报必须携带 `siteUrl`；服务端以 Agent 上报值登记 `server_node.site_url`。

## 4. 总体架构

```mermaid
flowchart LR
    subgraph CENTER["Monitoring.Api（中心）"]
        CLAIM["POST /agent/jobs/claim（按 siteUrl 路由）"]
        HB["POST /agent/heartbeat（agent + workers[]）"]
        MON["GET /archive/agents/monitor（聚合观测）"]
        DB[("Monitoring DB")]
    end
    WORKER["Monitoring.Worker：按网站集并行扫描（全量/增量水位）\n扫描到一批 → 立即入队创建 archive_job"] --> DB

    subgraph SITE_A["网站集 A：Archive.Agent 进程 1"]
        W1["worker 槽 1..N（Task.Run 并发）"]
        HB1["心跳 ≥5s"]
    end
    subgraph SITE_B["网站集 B：Archive.Agent 进程 2"]
        W2["worker 槽 1..N"]
        HB2["心跳 ≥5s"]
    end
    subgraph SITE_C["网站集 C：Archive.Agent 进程 3"]
        W3["worker 槽 1..N"]
        HB3["心跳 ≥5s"]
    end

    W1 -- claim/progress/complete --> CLAIM
    W2 -- claim/progress/complete --> CLAIM
    W3 -- claim/progress/complete --> CLAIM
    HB1 --> HB
    HB2 --> HB
    HB3 --> HB
    CLAIM --> DB
    HB --> DB
    MON --> DB
    WEB["Archive.vue 任务监控区（5s 轮询）"] --> MON
```

并发与一致性模型（沿用并强化现状）：

- **流水线**：扫描器（Worker）只写 `archive_item` + `archive_job`（INSERT，幂等去重），Agent 只 UPDATE 任务状态与进度；扫描与归档两个写入方向天然不冲突，可同时进行（边扫描边归档）。
- **领取（原子）**：每个 worker 槽独立循环 `ClaimJobAsync`；中心端候选查询按 `siteUrl` 过滤，并用 `WITH (UPDLOCK, READPAST)` 原子领取（跳过已被其他 worker 锁定的行，多进程并行领取互不阻塞），`claim_version` 乐观令牌兜底双保险（见 R9）。
- **租约**：任务租约 `lease_until`（默认 300s，进度上报自动顺延 5 分钟）——已有；worker 租约新增（见 §7）。
- **判死**：worker 心跳租约过期 → `Stale` → 前端"心跳中断"；其任务因 `lease_until` 过期可被同网站集其他 worker/Agent 重新领取。

## 5. 需求总览

| 编号 | 需求 | 优先级 |
|---|---|---|
| R1 | 每网站集一个独立 Agent 进程（配置 `SiteUrl` 绑定 + 中心登记） | P0 |
| R2 | claim 按网站集路由（Agent 只能领本网站集任务） | P0 |
| R3 | 进程内多线程归档（WorkerSlots 可配，任务级并发执行） | P0 |
| R4 | worker 级心跳 + 租约判死（心跳中断可见） | P0 |
| R5 | 吞吐统计（bytes/s）与进度条数据 | P1 |
| R6 | 前端 Archive.vue 任务监控区（5s 轮询、卡片式观测） | P0 |
| R7 | **边扫描边归档（流式）**：扫描按网站集并行，扫描到一批立即入队，Agent 立刻领取执行；全量+增量水位扫描 | P0 |
| R8 | 至少 3 个网站集并行生产验证（金丝雀，含大库） | P0 |
| R9 | **任务锁与幂等**：claim 原子领取、同一文件不重复建任务/执行 | P0 |
| R10 | **大库索引与查询性能**：claim/去重/监控查询覆盖索引、在线维护 | P1 |

## 6. 详细需求

### R1 每网站集一个独立 Agent 进程

- Agent 配置文件新增必填项 `SiteUrl`；缺省时启动告警并拒绝领取任务（可保留心跳以在中心显示"未绑定"）。
- 示例配置（每网站集一份，Windows Service 多实例安装，服务名建议 `ArchiveAgent-<siteKey>`）：

```json
{
  "AgentId": "ARCHIVE-AGENT-SITE-A",
  "SiteUrl": "https://sp2019.contoso.local/sites/siteA",
  "CenterBaseUrl": "http://monitor-center:5000",
  "Token": "agent-site-a-token",
  "FarmId": "SP2019-FARM-01",
  "PollIntervalSeconds": 15,
  "LeaseSeconds": 300,
  "WorkerSlots": 4,
  "HeartbeatIntervalSeconds": 5,
  "WorkerLeaseSeconds": 60,
  "ProgressIntervalBytes": 33554432,
  "MaxBytesPerSecond": 0,
  "BufferSize": 1048576,
  "VerifyAfterCommit": true,
  "MaxRetries": 3
}
```

- 中心端：心跳上报携带 `siteUrl`，登记到 `server_node.site_url`；`Agents.vue` 显示每个 ARCHIVE Agent 绑定的网站集。

### R2 claim 按网站集路由

- `POST /api/archive/agent/jobs/claim` 请求体新增 `siteUrl`（Agent 必传）。
- `ClaimJobAsync`（`ArchiveService.cs:365-423`）候选过滤增加 `j.SiteUrl == req.SiteUrl`（`archive_job` 新增冗余列 `site_url`，任务创建时从 `archive_item.site_url` 写入）。
- 未匹配到本网站集任务时返回 `null`（现状语义不变），worker 槽按 `PollIntervalSeconds` 重试。
- 兼容：中心端校验 Agent 上报的 `siteUrl` 必须与 `server_node.site_url` 一致，不一致视为配置漂移，拒绝领取并置状态 `ConfigMismatch`（参考 spmove 的 IdentityConflict 思路）。

### R3 进程内多线程归档

- 保留 `WorkerSlots` 语义（`AgentWorker.RunAsync` 已按槽起 `RunJobLoopAsync` 并行循环，`AgentWorker.cs:58-70`），本 PRD 将其明确为"进程内并发执行单元"，生产推荐 2~4。
- 每个 worker 槽：独立心跳上报 + 独立 claim 循环 + 独立执行 `ExecuteAsync`；槽之间无共享可变状态（执行器已无状态）。
- 单任务执行保持单线程流式拷贝（`ArchiveJobRunner.RunArchiveAsync`），并发 = 多任务并行，不引入文件级分片。
- 资源约束：`WorkerSlots × 2 × BufferSize` 为单进程内存下限预算（BufferSize 默认 1MB）；`MaxBytesPerSecond` 为进程级限速（>0 时按槽均分，避免多槽叠加超速）。
- **SOM 并发安全（关键改造）**：SharePoint Server Object Model 对象（`SPSite`/`SPWeb`/`SPFile`）线程不安全，不能跨线程共享。现状 `AgentWorker` 构造时创建的共享 gateway（`AgentWorker.cs:35` `_gateway = CreateGateway(_options)`）在多槽并发下必须改为**每 worker 槽一个独立 gateway 实例**（在 `RunJobLoopAsync(slot, ...)` 内创建并持有），或 gateway 内部每次操作新建 `SPSite`/`SPWeb`（SPSite 构造开销可接受，推荐按调用创建）；`LocalFileSharePointGateway` 无此问题但保持同一接口约定。

### R4 worker 级心跳与租约判死

- 上报协议：`POST /api/archive/agent/heartbeat` 请求体扩展为：

```json
{
  "agentId": "ARCHIVE-AGENT-SITE-A",
  "version": "1.1.0",
  "siteUrl": "https://sp2019.contoso.local/sites/siteA",
  "status": "Online",
  "workers": [
    { "slot": 1, "status": "Running", "currentJobId": 1024,
      "processedBytes": 67108864, "bytesPerSecond": 8500000,
      "successCount": 12, "failureCount": 0, "lastError": null },
    { "slot": 2, "status": "Idle", "currentJobId": null,
      "processedBytes": 0, "bytesPerSecond": 0, "successCount": 8, "failureCount": 1, "lastError": "E_IO" }
  ]
}
```

  - 一次调用同时更新 `server_node`（agent 级）+ 全部 worker 槽（新表 `archive_agent_worker`），避免 N 次请求。
  - Agent 内心跳循环频率改为 `HeartbeatIntervalSeconds`（默认 5s，参考 spmove ≥5s 节流）；worker 有活跃任务时心跳合并到同一请求，无任务时槽状态 `Idle` 也照常上报。
  - 心跳失败只记录日志不阻塞任务执行（现状 `RunHeartbeatLoopAsync` 已如此，`AgentWorker.cs:72-83`）。
- 判死规则（中心端聚合时计算，参考 spmove `JobLifecycleCoordinator.cs:733`）：

```
Stale 判定：worker.status ∈ (Running, Claiming) 且 worker.lease_expires_at < now
HeartbeatAt 刷新：每次心跳上报更新
Lease 顺延：每次心跳上报将 lease_expires_at = now + WorkerLeaseSeconds
```

- 前端展示：worker 状态映射 `Running/Idle/Stale/Offline`，`Stale` 译为"心跳中断"，红色高亮。

### R5 吞吐统计与进度条

- 中心端 `JobProgressAsync`（`ArchiveService.cs:426-440`）在更新 `bytes_processed` 时按两次上报差值/时间差计算 `bytes/s`，写入 `archive_job.bytes_per_second` 与 worker 表 `bytes_per_second`。
- 进度条：`bytes_processed / archive_item.file_length`（`file_length` 在 claim 响应已下发，`ArchiveService.cs:406`）；`file_length <= 0` 时显示"进行中"不确定进度条。
- `GET /api/archive/jobs/{id}` 返回体增加 `bytesPerSecond`。

### R6 前端 Archive.vue 任务监控区

- 在现有「归档与还原」页新增"任务监控"卡片区（位于页面顶部或独立 Tab），数据源新增聚合接口 `GET /api/archive/agents/monitor`。
- 每网站集（Agent）一张卡片，内容：
  - Agent 状态徽标：`Online / Offline / 心跳中断 / ConfigMismatch`；
  - 绑定网站集 URL、Agent 版本、最后心跳时间（北京时间，参考 spmove 时区处理）；
  - worker 槽明细表：槽位、状态、当前任务 ID、文件名、进度条（%）、吞吐（bytes/s）、成功/失败计数；
  - 任务终态统计（本网站集已完成/失败数）。
- 自动轮询：5s `setInterval`，Agent 全部离线或页面隐藏时暂停（参考 spmove `list/index.vue:401-427`）；完成/失败/中断状态变化即时刷新。
- 交互：点击 worker 槽可跳转到对应任务详情；"心跳中断"行提供"查看日志"提示（指向 Agent 本地 `logs/archive-agent.log`）。

### R7 边扫描边归档（流式）+ 全量/增量水位扫描

**流程闭环**（替代现状"扫描完→审批→建任务"两阶段）：

```
扫描器（Monitoring.Worker，按网站集并行）
  → 遍历站点文件（首次全量 / 之后按水位增量）
  → 幂等去重（已归档且未变更 → 跳过）
  → 每批次（默认 500 条）立即：建 archive_item（ArchivePending）+ 建 archive_job（ArchivePending, site_url 冗余）
  → 推进水位/分页 token
Agent worker 槽（每网站集专属进程，多线程）
  → claim（按 siteUrl 原子领取）→ 执行 → complete/fail 回写
```

- **按网站集并行**：每个网站集一个独立扫描任务，`Task.WhenAll` 并行（`ArchiveCandidateScanJob.cs`），单站点异常仅记录该站点，不中断其他站点。
- **全量+增量水位**：
  - 首次扫描（或水位缺失）：全量遍历，逐批次建水位（`archive_scan_state`，见 §7.4），中途失败可从最后成功水位断点续扫，不重复扫描；
  - 后续轮次：只处理 `modified_time > watermark` 的文件（SOM 用 `SPQuery`/`SPFolder` 遍历 + 分页 token），大幅降低超大文档库的每轮扫描成本；
  - 水位推进时机：**批次全部成功落库后**才推进；批次内失败则该批不推进（下轮重扫，靠幂等去重保证不重复建任务）。
- **批次与积压控制**（超大文档库防任务爆炸）：
  - 单轮入队限额：每批次 500 条，且每轮扫描最多入队 `Archive:ScanMaxQueuePerRun`（默认 5000）条，防止百万级文件一次性全建 `archive_job`；
  - 入队速率限流：`Archive:ScanEnqueuePerMinute`（默认 3000 条/分钟），与 Agent 归档吞吐匹配，保持队列深度可控；
  - 任务优先级：按 `modified_time` 升序入队（老文件先归档），`archive_job.priority` 随之赋值。
- **扫描状态可见**：`archive_scan_state.scan_status`（Idle/Running/Paused/Failed）+ 已扫描/已入队计数 + 水位时间，供前端监控区展示（见 R6）。
- 策略级手动"扫描候选"按钮保留，但行为变为：**立即执行一轮全量/增量扫描并直接入队归档**（不再产生待审列表）。

### R8 三网站集并行验证（验收场景）

- 部署 3 个 Agent 进程（网站集 A/B/C），各 `WorkerSlots=4`，同时：每网站集发起扫描 + 各 10 个文件归档任务。
- 预期：3 个进程并行执行互不等待；单进程 4 个任务进度条同时推进；前端 5s 内看到全部 24 个任务的状态与心跳。
- 大库专项：在单网站集 50 万文件规模验证——扫描开始后首批任务 <60s 进入执行（边扫描边归档生效）；水位推进正确；二次扫描只产生变更文件的增量任务。

### R9 任务锁与并发控制

目标：多 Agent 进程 × 多 worker 槽并发下，**不重复领取、不重复执行、不重复建任务**，且无死锁、锁竞争可控。

1. **claim 原子领取**（改造 `ClaimJobAsync`，`ArchiveService.cs:365-423`）：候选查询改为单条原子 SQL，`UPDLOCK` 锁定目标行 + `READPAST` 跳过已被其他事务锁定的行，多 worker 并行领取互不阻塞：

```sql
UPDATE TOP (1) [archive_job] WITH (UPDLOCK, READPAST)
SET [lease_owner] = @agentId,
    [lease_until] = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()),
    [status] = N'Running',
    [claim_version] = [claim_version] + 1,
    [started_at] = ISNULL([started_at], SYSUTCDATETIME())
OUTPUT INSERTED.[id], INSERTED.[job_type], INSERTED.[archive_id], INSERTED.[claim_version]
WHERE [site_url] = @siteUrl
  AND (
        ([status] IN (N'ArchivePending', N'RestoreRequested')
         AND ([lease_until] IS NULL OR [lease_until] < SYSUTCDATETIME()))
        OR
        ([status] = N'Running' AND [lease_until] < SYSUTCDATETIME())   -- 租约过期的遗留任务重领
      )
  AND EXISTS (SELECT 1 FROM [archive_item] i WHERE i.[archive_id] = [archive_job].[archive_id]);
```

   - `claim_version` 递增保留，作为下游 progress/complete/fail 接口的乐观令牌（现有 `IsCurrentLease` 校验不变）；
   - 实现方式：EF 中执行原生 SQL（`ExecuteSqlInterpolated`/`FromSql`），或存储过程 `sp_archive_claim_job`（推荐，便于 `sp_getapplock` 兜底与调试）；
   - 锁粒度：单行（UPDLOCK 行锁），`TOP (1)` 限制单次只锁一行，杜绝表锁/锁升级；
   - 遗留候选（`lease_until` 过期重领）场景：`Running AND lease_until < now` 的行也纳入候选（现有逻辑保留），用同一原子 SQL 覆盖。

2. **建任务幂等去重**（扫描器侧）：
   - 幂等键 = `(site_url, original_url)`，且 `file_length`/`modified_time` 与已归档记录一致 → 跳过（文件未变）；
   - 已存在 `ArchivePending`/`Running` 的未完成任务 → 跳过（防重复入队）；
   - 唯一索引兜底（§7.2b `ux_archive_item_site_url`）：并发扫描/重复扫描时靠唯一约束拒绝重复 INSERT，捕获冲突后忽略重试，保证同一文件只产生一个 `archive_item`；
   - `archive_job` 不重复创建：以 `archive_item.status` 状态机为准（`ArchivePending → Running → Archived/Failed`），建 job 前检查 item 状态。

3. **SOM 线程安全**：见 R3——每 worker 槽独立 gateway/SPSite 实例；扫描器侧每网站集扫描任务持有自己的 `SPSite` 上下文，禁止跨扫描任务共享。

4. **死锁与锁升级预防**：
   - 扫描批次 INSERT 使用分批短事务（每批 100~500 行一次性提交），禁止长事务持有大量行锁；
   - 任务状态 UPDATE 全部带 `WHERE id = ? AND claim_version = ?` 单行条件（现状已如此），避免大表更新触发行锁升级；
   - 捕获 SQL 1205 死锁：重试 3 次（指数退避），仍失败则按重试策略回退任务（参考 spmove `SPFileHelper.cs:1644-1649` 死锁跳过不中断业务的做法）；
   - 心跳 upsert 走 `agent_id + worker_slot` 唯一键，单行粒度，无锁竞争。

### R10 大库索引与查询设计

适用规模：单网站集百万级文件、`archive_job`/`archive_item` 千万级行。原则：**所有高频查询（claim、幂等去重、监控聚合、按 site 统计）必须走覆盖索引，禁止全表扫描**。

| 索引 | 服务查询 | 说明 |
|---|---|---|
| `ix_archive_job_site_status`：`(site_url, status) INCLUDE (priority, lease_until, lease_owner, claim_version, job_type, archive_id, bytes_processed)` | claim 候选（R9 SQL 的 WHERE site_url+status+lease_until，ORDER BY priority） | 覆盖索引，领任务零回表；含 `lease_until` 支持过期重领谓词 |
| `ix_archive_job_status`：`(status) INCLUDE (id)` | 全局统计/告警扫库（`ArchivePending` 积压计数） | 低频率但大表扫描成本高，必须索引 |
| `ux_archive_item_site_url`：唯一 `(site_url, original_url)`（原 URL 长度超 900 字节时改用 `HASHBYTES` 派生列，`nvarchar(450)` 内） | 幂等去重（R9-2） | 唯一约束兜底并发重复 INSERT |
| `ix_archive_item_site_status`：`(site_url, status)` | 前端按 site 统计/监控聚合 | 覆盖按 site 的状态分布（注意与 sql/01 的单列 `ix_archive_item_status` 区分） |
| `ix_archive_agent_worker_site`：`(site_url, status)` | 监控聚合 worker 明细 | 见 §7.3 |
| `archive_scan_state` PK `(policy_id)` | 扫描水位读写 | 单行粒度，无索引问题 |

- 查询规范：claim 的 `ORDER BY priority, id` 用 `(site_url, status, priority, id)` 前缀一致；`EXISTS` 子查询走 `ux_archive_item_site_url`（或 PK `archive_id`）；`archive_id` 为 `nvarchar(64)` 字符串键，Join 双方类型一致避免隐式转换。
- **维护**（大表在线）：碎片 >30% 在线重建（`ALTER INDEX ... REBUILD WITH (ONLINE = ON)`）、5%~30% 重组，低峰窗口由 `Monitoring.Worker` 定时任务执行；每日更新统计信息（`UPDATE STATISTICS ... WITH FULLSCAN` 抽样）；用 `sys.dm_db_index_physical_stats` + 执行计划回归测试守护上述索引不被查询绕过。
- **验证手段**：100 万行压测库上对 claim/去重/监控三条查询做执行计划断言（无 `Table Scan`/`Key Lookup` 回表），并纳入 CI 性能回归。

## 7. 数据模型变更

### 7.1 `server_node` 增加列（升级脚本 `sql/1x_upgrade_archive_site_agent.sql`）

```sql
ALTER TABLE [server_node] ADD [site_url] nvarchar(1000) NULL;
```

### 7.2 `archive_job` 增加列

```sql
ALTER TABLE [archive_job] ADD
    [site_url] nvarchar(1000) NULL,        -- 冗余任务归属网站集，claim 按 site 过滤
    [bytes_per_second] bigint NULL;        -- 吞吐（中心端计算）
GO
-- 回填：UPDATE j SET site_url = i.site_url FROM archive_job j JOIN archive_item i ON i.archive_id = j.archive_id;
GO
-- claim 覆盖索引（R10）：过滤 + 排序 + 租约谓词零回表
CREATE INDEX [ix_archive_job_site_status] ON [archive_job] ([site_url], [status])
    INCLUDE ([priority], [lease_until], [lease_owner], [claim_version], [job_type], [archive_id], [bytes_processed]);
GO
CREATE INDEX [ix_archive_job_status] ON [archive_job] ([status]) INCLUDE ([id]);
GO
```

### 7.2b `archive_item` 幂等索引（R9-2）

```sql
-- 同一文件只允许一条记录；URL 超长（>900 字节）时用 HASHBYTES 派生列做唯一键
ALTER TABLE [archive_item] ADD [url_hash] AS (CONVERT(binary(16), HASHBYTES('MD5', LOWER([site_url]) + N'|' + LOWER([original_url])))) PERSISTED;
GO
CREATE UNIQUE INDEX [ux_archive_item_site_url] ON [archive_item] ([url_hash]);
GO
CREATE INDEX [ix_archive_item_site_status] ON [archive_item] ([site_url], [status]);
GO
```

### 7.3 新表 `archive_agent_worker`（worker 级心跳，参考 JobWorkerHeartbeat）

```sql
CREATE TABLE [archive_agent_worker] (
    [id] bigint NOT NULL IDENTITY,
    [agent_id] nvarchar(100) NOT NULL,          -- 所属 Agent（= server_node.agent_id）
    [site_url] nvarchar(1000) NULL,             -- 网站集归属（冗余，便于按 site 查询）
    [worker_slot] int NOT NULL,                 -- 槽位号 1..WorkerSlots
    [status] nvarchar(30) NOT NULL,             -- Running / Idle / Claiming / Stale / Offline
    [current_job_id] bigint NULL,               -- 当前任务
    [processed_bytes] bigint NOT NULL DEFAULT 0,
    [bytes_per_second] bigint NULL,             -- 吞吐
    [success_count] int NOT NULL DEFAULT 0,     -- 本进程累计成功任务数
    [failure_count] int NOT NULL DEFAULT 0,
    [last_error] nvarchar(2000) NULL,
    [heartbeat_at] datetime2 NULL,              -- 最近心跳
    [lease_expires_at] datetime2 NULL,          -- 租约到期（= heartbeat_at + WorkerLeaseSeconds）
    [started_at] datetime2 NULL,                -- 进程启动时间
    CONSTRAINT [pk_archive_agent_worker] PRIMARY KEY ([id]),
    CONSTRAINT [uq_archive_agent_worker] UNIQUE ([agent_id], [worker_slot])
);
GO
CREATE INDEX [ix_archive_agent_worker_site] ON [archive_agent_worker] ([site_url], [status]);
GO
```

### 7.4 新表 `archive_scan_state`（扫描水位/断点续扫，R7）

```sql
CREATE TABLE [archive_scan_state] (
    [policy_id] bigint NOT NULL,                -- 绑定 archive_policy.id，一策略一行
    [site_url] nvarchar(500) NOT NULL,
    [scan_status] nvarchar(30) NOT NULL,        -- Idle / Running / Paused / Failed
    [watermark_utc] datetime2 NULL,             -- 增量水位：只扫 modified_time > watermark 的文件
    [next_page_token] nvarchar(200) NULL,       -- SOM 分页游标（断点续扫）
    [last_scan_started_utc] datetime2 NULL,
    [last_scan_completed_utc] datetime2 NULL,
    [items_scanned_total] bigint NOT NULL DEFAULT 0,   -- 本轮已扫描文件数
    [items_queued_total] bigint NOT NULL DEFAULT 0,    -- 本轮已入队任务数
    [last_error] nvarchar(2000) NULL,
    CONSTRAINT [pk_archive_scan_state] PRIMARY KEY ([policy_id])
);
GO
-- 水位推进时机：批次全部落库成功后才更新 watermark_utc/next_page_token（失败批次下轮重扫，靠幂等去重兜底）
```

## 8. API 变更

| 接口 | 变更 |
|---|---|
| `POST /api/archive/agent/heartbeat` | 请求体扩展 `siteUrl` + `workers[]`（见 R4）；服务端同时更新 `server_node` 与 `archive_agent_worker`（upsert，`agent_id+worker_slot` 唯一键） |
| `POST /api/archive/agent/jobs/claim` | 请求体新增 `siteUrl`；候选按 `archive_job.site_url` 过滤；领取改为**原子 SQL（UPDLOCK/READPAST）+ `claim_version` 兜底**（R9）；`siteUrl` 与登记值不一致返回 `ConfigMismatch` |
| `POST /api/archive/agent/jobs/{id}/progress` | 服务端计算并写 `bytes_per_second`；顺延租约逻辑不变 |
| `GET /api/archive/agents/monitor`（新） | 聚合返回：每 Agent（ARCHIVE 角色）：`server_node` 心跳 + `site_url` + `workers[]`（含 Stale 判定结果）+ 该网站集任务摘要（总数/进行中/完成/失败）+ **扫描状态（`archive_scan_state`：Running/水位/已扫描/已入队/积压深度）**，供前端 5s 轮询 |
| `GET /api/archive/jobs/{id}` | 返回体增加 `bytesPerSecond`、`siteUrl` |
| `POST /api/archive/policies/{id}/scan` | 语义变更：手动触发一轮全量/增量扫描并**直接入队归档**（不再产生待审列表） |

兼容性：旧 Agent（不带 `siteUrl`/`workers`）按现状处理——claim 不过滤（可领任意网站集）、心跳只更新 `server_node`；升级期间新旧 Agent 可并存，前端对缺失 worker 明细的 Agent 显示"旧版 Agent，无任务级心跳"。**旧版 Agent 与流式扫描不冲突**：扫描入队后旧 Agent 同样能领取执行，仅缺失网站集隔离与观测。Archive.vue 审批区保留但标注"流式模式下不再拦截"（`require_approval` 仅记录）。

## 9. 配置变更

### 9.1 Agent 配置（新增字段）

| 字段 | 默认 | 说明 |
|---|---|---|
| `SiteUrl` | 空（必填） | 绑定网站集 URL；为空则拒绝 claim 并告警 |
| `HeartbeatIntervalSeconds` | 5 | agent+worker 心跳上报频率（≥5s，参考 spmove 节流） |
| `WorkerLeaseSeconds` | 60 | worker 心跳租约；`WorkerLeaseSeconds × 3` 内无心跳判 Stale |
| `WorkerSlots` | 1（生产建议 2~4） | 进程内并发槽（现状已有） |

### 9.2 中心配置（appsettings / 配置页）

| 键 | 默认 | 说明 |
|---|---|---|
| `Archive:ScanParallelism` | 网站集数（上限 8） | 扫描并行度（每网站集一个扫描任务） |
| `Archive:ScanIntervalMinutes` | 60 | 增量扫描轮询间隔（全量完成后按水位增量） |
| `Archive:ScanBatchSize` | 500 | 单批次入队条数（批次落库成功才推进水位） |
| `Archive:ScanMaxQueuePerRun` | 5000 | 单轮最多入队任务数（防大库一次性全建 job） |
| `Archive:ScanEnqueuePerMinute` | 3000 | 入队速率限流（条/分钟），与 Agent 归档吞吐匹配 |

### 9.3 部署

- 每个网站集安装一个 Windows Service 实例：`ArchiveAgent-<siteKey>`（同一 exe、不同 `archiveagent.config.json`/服务名）。
- 现有 `scripts/Deploy-Service.ps1` 扩展为支持多实例参数（`-ServiceName`、`-ConfigPath`）。
- 金丝雀：先在 1 个网站集部署新版（WorkerSlots=2），验证心跳/进度正常后扩展到 3 个网站集。

## 10. 非功能需求

- **性能**：单 Agent 进程 `WorkerSlots=4` 时，4 个任务并发执行且进度条可观测（bytes/s 有值）；3 进程并行时中心 claim/心跳接口 QPS ≤ 3 × (1/5s + 4/15s) ≈ 1.4/s，无压力。
- **大库查询**：百万级 `archive_job`/千万级 `archive_item` 下，claim/幂等去重/监控查询执行计划无全表扫描（R10 覆盖索引）；单 claim 请求 P95 < 50ms。
- **锁与并发**：多 Agent × 多槽并发领取无死锁、无重复领取；扫描与归档并发写入方向不同（INSERT vs UPDATE），无锁竞争；死锁（1205）自动重试 3 次。
- **资源**：单进程内存 ≈ `WorkerSlots × 2 × BufferSize` + 基线（实测基线 <200MB）；CPU 受 `MaxBytesPerSecond` 与槽数自然约束。
- **可靠性**：心跳上报失败不阻塞任务；worker 心跳租约过期后任务可被同网站集其他 worker 重新领取（`lease_until` 过期机制，现状已有）；中心端接口全部幂等（upsert）；扫描批次失败不推进水位（下轮重扫，幂等去重兜底）。
- **可运维**：Agent 本地日志增加槽位上下文（`[slot=2][job=1024]` 前缀）；`Agents.vue` 展示 `site_url` 与心跳新鲜度；索引维护（在线重建/重组/统计更新）由 `Monitoring.Worker` 低峰窗口定时执行。

## 11. 验收标准

| # | 验收项 | 验证方式 |
|---|---|---|
| A1 | 配置 3 个网站集（3 个 Agent 进程），各自扫描同时进行，单站点扫描异常不影响其他 | 金丝雀环境实测 + 日志 |
| A2 | `WorkerSlots=4` 时单进程 4 个任务并发执行，进度条同时推进 | 前端观测 + `archive_job.status=Running` 计数 |
| A3 | 前端 5s 内看到进度/吞吐更新；`bytes_per_second` 有非零值 | 前端实测 |
| A4 | kill 某 Agent 进程 → 60s 内该网站集 worker 显示"心跳中断"，其任务在租约过期后可由同网站集其他 Agent 重领 | 实测 + 接口断言 |
| A5 | 网站集 A 的 Agent 领不到网站集 B 的任务（claim 路由隔离） | 接口断言：跨 site claim 返回 null |
| A6 | 旧版 Agent（无 siteUrl）升级期间可正常领取任务（兼容） | 混合部署实测 |
| A7 | 心跳/claim/progress 接口幂等，重复上报不产生脏数据 | 单元/集成测试 |
| A8 | 至少 3 个网站集 × 每进程 4 槽同时归档，中心无死锁、无任务重复执行（`claim_version` 仍生效） | 压力验证 + `archive_event` 检查 |
| A9 | **边扫描边归档**：50 万文件库，扫描开始后首批任务 <60s 进入执行；扫描与归档同时进行互不阻塞 | 金丝雀实测 + 前端观测 |
| A10 | **增量水位**：二次扫描只产生新增/变更文件的增量任务（实测行数 = 变更数）；水位断点续扫不重复 | 实测 + `archive_scan_state` 断言 |
| A11 | **幂等**：同一文件重复扫描/并发扫描不产生第二条 `archive_item`/`archive_job`（唯一索引兜底） | 并发扫描实测 + 唯一约束冲突计数为 0 |
| A12 | **原子领取**：5 worker 并发领取 500 任务，无重复领取（`archive_event` 每 job 仅一次执行）、无死锁 | 压力验证 + 事件审计 |
| A13 | **索引**：100 万行 `archive_job` 上 claim 查询执行计划无 Table Scan/Key Lookup，P95 < 50ms | 压测库执行计划断言 + CI 性能回归 |
| A14 | 索引在线重建/重组在低峰窗口可执行，业务不中断 | 实测 `ONLINE=ON` 重建 |

**验收达成情况（2026-08-11 评估）**：

| 验收 | 状态 | 证据 / 缺口 |
|---|---|---|
| A1 | ✅ 达标 | 本地端到端 3 网站集并行（agents=3 sites=3 scans=3）+ ParallelGroups 测试；单策略异常隔离（ScanGroupAsync try/catch） |
| A2 | ✅ 达标 | e2e A2：3 Agent × 4 槽并发，每 site completed=4/failed=0，每槽 successCount=1；"进度条同时推进"靠 monitor 数据验证（浏览器实测见 A3） |
| A3 | ✅ 达标（数据层+代码） | `bytes_per_second` 非零（Progress_ComputesBytesPerSecond）；workers 进度随心跳更新（upsert 测试 1024→2048）；前端 5s 轮询（Archive.vue setInterval 5000 + 清理）+ 构建通过；**浏览器实测待环境**（无浏览器自动化） |
| A4 | ✅ 达标 | kill → 心跳中断（e2e A4：15s 租约内 12 worker 全 Stale）+ **租约过期重领**（Claim_Reclaims_WhenLeaseExpired：Running+lease 过期→同 site 其他 Agent 重领，claim_version 递增） |
| A5 | ✅ 达标 | Claim_SiteMismatch_ReturnsConfigMismatch + Claim_FiltersBySiteUrl |
| A6 | ✅ 达标（协议层） | LegacyAgent_HeartbeatAndClaim_WithoutSiteUrl：旧版心跳/claim 不 400、全局池可领、monitor siteUrl=null；**旧版二进制混跑实测待环境**（协议兼容已验证） |
| A7 | ✅ 达标 | Heartbeat upsert 幂等测试（重复上报不产生脏数据） |
| A8 | ✅ 达标（本地） | e2e A2（3×4 并发 completed=12）+ ConcurrentClaims_NoDuplicateLease（30 worker × 20 job 零重复） |
| A9 | ❌ 未验证 | **50 万文件压测库未建**（环境依赖，见 §13）；架构满足（批次级入队，首批文件落库即入队） |
| A10 | ⚠️ 部分 | 增量 ✅（IncrementalScan_Watermark_SkipsUnchangedFiles：二次扫描只入队新文件）；**断点续扫（next_page_token）未实测**（LocalFile 网关无 SOM 分页） |
| A11 | ✅ 达标 | 幂等去重 + 唯一索引冲突捕获（ScanStreamTests + 并发扫描测试） |
| A12 | ✅ 达标 | ConcurrentClaims_NoDuplicateLease（30 worker × 20 job 零重复领取，无死锁） |
| A13 | ✅ 达标（20 万行实测） | IndexMaintenanceTests：20 万行库上候选 SELECT 走 `Index Seek`（ix_archive_job_site_status 覆盖索引，无 Table Scan/Key Lookup）；claim UPDATE 热数据 <100ms（防 CI 抖动阈值，实测打印）；顺带修复 EF 模型缺 claim 覆盖索引与 item 幂等唯一索引（EnsureCreated 建库与 sql/34 对齐）。100 万行压测库实测仍待环境（P95 语义） |
| A14 | ✅ 达标 | IndexMaintenanceTests：archive_job 全部索引 `ONLINE=ON` 在线重建实测成功（SQL Server 2019） |

## 12. 里程碑建议

| 阶段 | 内容 | 交付物 |
|---|---|---|
| M1（P0） | R1 + R2 + R9：`SiteUrl` 绑定、claim 原子领取（UPDLOCK/READPAST）、幂等去重、server_node/archive_job/archive_item 迁移 | 升级脚本 + 存储过程 + 单元测试 |
| M2（P0） | R3 + R4 + R5：worker 心跳表、心跳协议扩展、多线程验证（含 SOM 每槽独立实例）、吞吐统计 | `archive_agent_worker` 表 + Agent 改造 + 测试 |
| M3（P0） | R7：流式扫描（边扫描边入队）、全量/增量水位、批次与积压控制 | `archive_scan_state` 表 + 扫描器改造 + 测试 |
| M4（P0） | R6 + R10：Archive.vue 任务监控区（含扫描状态）+ 聚合接口 + 索引与维护任务 | 前端页面 + 索引脚本 + 维护任务 + 联调 |
| M5（P0） | R8：3 网站集金丝雀验收（含 50 万文件大库场景，A1~A14） | 验证报告 + 部署脚本多实例化 |

## 13. 风险与回滚

| 风险 | 影响 | 缓解 |
|---|---|---|
| claim 路由误配（Agent 声明 siteUrl 与任务不符） | 任务无人领/被错领 | 中心端 `ConfigMismatch` 拒绝 + 前端状态徽标；配置漂移告警 |
| worker 心跳表膨胀 | 存储增长 | 仅保留在线 Agent 行（Agent 停用即清理），行数 = Agent 数 × WorkerSlots，可忽略 |
| 多槽并发放大 SharePoint 服务器压力 | 源服务器过载 | `MaxBytesPerSecond` 进程级限速 + `WorkerSlots` 从 2 起逐步上调 |
| 旧 Agent 混跑期间观测不完整 | 前端缺 worker 明细 | 前端显示"旧版 Agent"提示，M2 后强制升级 |
| 扫描并行冲击源服务器 | 扫描期负载 | `Archive:ScanParallelism` 可配 + 每网站集独立扫描间隔 + 入队限速 |
| 大库首扫时间过长（全量阶段） | 水位建立慢，归档启动晚 | 批次级水位推进：首批文件落库即入队，首轮扫描未结束前归档已开始（边扫描边归档保证） |
| 扫描批次失败导致重复扫描 | 下轮重扫放大 I/O | 幂等去重（唯一索引）+ 失败仅回退该批次水位；批次大小可调小 |
| 大表锁升级/长事务 | claim 阻塞、扫描卡死 | 单行 UPDATE + 分批短事务（100~500 行）+ 1205 死锁自动重试 |
| 幂等键冲突（同文件并发建任务） | 重复任务 | 唯一索引拒绝 + 捕获冲突忽略重试；`archive_job` 建前查 item 状态 |
| M5 远程金丝雀（本机 → 测试服务器 WIN-0HCOS5TO4J1） | 远程 Agent 心跳连通性未验证 | 部署链路已验证（schtasks RPC、本机 HTTP、远程下载解压启动、诊断回传）；心跳验证需管理员先放行本机入站防火墙：`netsh advfirewall firewall add rule name="ArchiveCanary" dir=in action=allow protocol=TCP localport=5099,18080`，然后重跑 `tools/e2e-remote-canary.sh`（服务器 IPv4 会漂移，先按 MAC 00-0c-29-7e-8c-b7 经 arp 确认当前 IP） |

回滚：Agent 二进制回退旧版即恢复"全局池领取"行为（新旧协议兼容）；`archive_agent_worker` 为增量表，回滚不删数据；`server_node.site_url`/`archive_job.site_url` 为可空列，不影响旧代码。

## 14. 附：现状与目标对照

| 维度 | 现状 | 目标 |
|---|---|---|
| 网站集 | 全局任务池，任何 Agent 可领 | 每网站集专属 Agent 进程，claim 按 site 路由 |
| 并发 | 全局 WorkerSlots（默认 1） | 每进程 WorkerSlots（建议 2~4），每网站集独立并发 |
| 心跳 | Agent 级（server_node，15s） | Agent 级 + worker 级（≥5s，租约判死"心跳中断"） |
| 进度 | bytes_processed 存储无展示 | 前端 5s 轮询进度条 + 吞吐（bytes/s） |
| 扫描 | 顺序遍历全部站点，扫描完才归档（两阶段） | 按网站集并行的**边扫描边归档** + 全量/增量水位，批次级积压控制 |
| 领取 | 乐观令牌冲突重试（无原子锁） | SQL 原子领取（UPDLOCK/READPAST）+ `claim_version` 兜底 |
| 查询 | 大表无覆盖索引（潜在全表扫描） | claim/去重/监控全覆盖索引 + 在线维护 |
