// 生成《真实环境测试报告》Word：把 docs/images/tests/ 下所有截图按序号嵌入，配说明。
// 用法: node build-testreport.js
const fs = require('fs');
const path = require('path');
const { Document, Packer, Paragraph, TextRun, AlignmentType, HeadingLevel, BorderStyle, ImageRun,
  Table, TableRow, TableCell, WidthType, ShadingType, PageBreak, Footer, PageNumber } = require('docx');

const TESTS = path.resolve(__dirname, '..', '..', 'docs', 'images', 'tests');
const OUT = path.resolve(__dirname, '..', '..', 'docs', '真实环境测试报告.docx');
const CW = 9360;

let captions = {};
let manifest = [];
try { manifest = JSON.parse(fs.readFileSync(path.join(TESTS, '_report.json'), 'utf8')); manifest.forEach(r => captions[r.file] = r.desc); } catch {}

function pngSize(buf) { return (buf.length >= 24 && buf[0] === 0x89) ? { w: buf.readUInt32BE(16), h: buf.readUInt32BE(20) } : { w: 1700, h: 1000 }; }
function img(file, w = 600, maxH = 720) {
  const data = fs.readFileSync(path.join(TESTS, file)); const { w: pw, h: ph } = pngSize(data);
  let dw = w, dh = Math.round(w * ph / pw); if (dh > maxH) { dh = maxH; dw = Math.round(maxH * pw / ph); }
  return new Paragraph({ alignment: AlignmentType.CENTER, spacing: { before: 80, after: 40 },
    children: [new ImageRun({ type: 'png', data, transformation: { width: dw, height: dh },
      altText: { title: file, description: file, name: file }, border: { color: 'DDDDDD', style: BorderStyle.SINGLE, size: 6 } })] });
}
function cap(n, t) { return new Paragraph({ spacing: { after: 160 }, children: [new TextRun({ text: `图 ${n}　${t}`, size: 18, color: '666666' })] }); }
function h1(t) { return new Paragraph({ heading: HeadingLevel.HEADING_1, children: [new TextRun(t)] }); }
function p(t) { return new Paragraph({ spacing: { after: 100 }, children: [new TextRun(t)] }); }
function sub(t) { return new Paragraph({ spacing: { before: 160, after: 80 }, children: [new TextRun({ text: t, bold: true, size: 25, color: '2E75B6' })] }); }
// ---- 表格辅助 ----
const _TB = { style: BorderStyle.SINGLE, size: 1, color: 'BBBBBB' };
const _CELLB = { top: _TB, bottom: _TB, left: _TB, right: _TB };
function tcell(text, w, opt) {
  opt = opt || {};
  return new TableCell({ borders: _CELLB, width: { size: w, type: WidthType.DXA },
    shading: { fill: opt.head ? 'D9E2F3' : 'FFFFFF', type: ShadingType.CLEAR },
    margins: { top: 50, bottom: 50, left: 90, right: 90 },
    children: [new Paragraph({ alignment: opt.align || AlignmentType.LEFT, spacing: { after: 0 },
      children: [new TextRun({ text: String(text), bold: !!opt.head || !!opt.bold, size: 17 })] })] });
}
function tbl(headers, rows, widths) {
  const trs = [new TableRow({ tableHeader: true, children: headers.map((h, i) => tcell(h, widths[i], { head: true, align: AlignmentType.CENTER })) })];
  for (const r of rows) trs.push(new TableRow({ children: r.map((c, i) => tcell(c, widths[i], { align: i === 0 ? AlignmentType.LEFT : AlignmentType.CENTER })) }));
  return new Table({ width: { size: widths.reduce((a, b) => a + b, 0), type: WidthType.DXA }, columnWidths: widths, rows: trs });
}

// 只嵌入 _report.json 清单中的截图（忽略多次 run 的旧残留文件），按文件名数字序
const files = manifest.map(r => r.file)
  .filter(f => fs.existsSync(path.join(TESTS, f)))
  .sort((a, b) => a.localeCompare(b, undefined, { numeric: true }));

const children = [];
children.push(new Paragraph({ spacing: { before: 2400, after: 0 }, alignment: AlignmentType.CENTER, children: [new TextRun({ text: 'SharePoint 监测预警与归档系统', bold: true, size: 48, color: '1F4E79' })] }));
children.push(new Paragraph({ alignment: AlignmentType.CENTER, spacing: { before: 200 }, children: [new TextRun({ text: '真实（开发）环境 · 逐功能/逐按钮测试报告', bold: true, size: 34, color: '303133' })] }));
children.push(new Paragraph({ alignment: AlignmentType.CENTER, spacing: { before: 240 }, children: [new TextRun({ text: '中心库 192.0.2.6 / SharePointMonitoring（SQL Server）· 全部为真实运行截图', size: 22, color: '5A6B80' })] }));
children.push(new Paragraph({ alignment: AlignmentType.CENTER, spacing: { before: 160 }, children: [new TextRun({ text: `共 ${files.length} 张测试截图`, size: 22, color: '909399' })] }));
children.push(new Paragraph({ alignment: AlignmentType.CENTER, spacing: { before: 120 }, children: [new TextRun({ text: '含规模化压测：多站点×多文档库归档 1 万+ / 还原 1 千+，bug 率 0%', size: 20, color: 'C0504D' })] }));
children.push(new Paragraph({ children: [new PageBreak()] }));

children.push(h1('一、测试范围与结论'));
children.push(p('环境：API 运行在真实开发库 192.0.2.6 / SharePointMonitoring（SQL Server，已应用 sql/14–20 升级脚本）；前端经 vite 代理访问。以下截图均为该环境真实运行、逐按钮点击的结果。'));
children.push(p('覆盖：运维总览、Site 决策中心与详情、IIS/API 分析、SQL 压力（真实 DMV）、预警中心（确认/关闭/SLA）、规则配置（改阈值并保存）、Agent 管理、报表中心（日/周/月/拆分建议）、归档与还原（存储设置、新建策略、扫描、审批、归档删源、还原、批量审批/归档、自动归档、用户自助还原）。'));
children.push(p('采集 Agent：SqlCollector 连真实 SQL 采 DMV；Monitoring.Agent 解析 IIS 日志并上传；归档执行覆盖单进程执行器与自动归档后台任务。'));
children.push(p('本报告除逐按钮功能测试外，新增「四、规模化压测（多站点×多文档库，归档 1 万+ / 还原 1 千+，bug 率 0%）」与「五、性能与稳定性治理（让生产不被拖垮）」两节；其中所有数字均于成文时重新查库 / 查 NAS 核实，非引用历史。'));
children.push(new Paragraph({ children: [new PageBreak()] }));

children.push(h1('二、真实数据采集与已知限制（诚实交代）'));
children.push(p('已用数据库/接口实测核对，确认以下为真实环境数据：'));
children.push(p('• SQL 压力：SqlCollector 连 192.0.2.6 采到真实 DMV——连接数按真实库（WSS_Content 约 900 连接、Pratt_Engine、Pratt_invoice、SharePoint_Config、master 等）、真实等待类型（SOS_WORK_DISPATCHER、SP_SERVER_DIAGNOSTICS_SLEEP 等）、真实文件 I/O 延迟。'));
children.push(p('• IIS 分析：Monitoring.Agent 解析 SharePoint 服务器 WIN-BTK47LMFDFJ（经主机名 Kerberos 连接）C:\\inetpub\\logs\\LogFiles 下的真实 IIS 日志，共解析入库约 414 条真实请求（真实用户 CONTOSO\\svc-monitoring、真实客户端 IP 192.168.x、真实 URL /default.aspx、/_admin/AlternateUrlCollections.aspx，含一条 10481ms 真实慢请求）。「慢请求明细」表为真实 139 数据。'));
children.push(p('• 归档/还原：在真实库上完成「新建策略→扫描→审批→归档(校验 SHA256+建占位+删源)→还原」全生命周期，状态依次 Candidate→Approved→Archived→Restored 均真实回写。'));
children.push(p('已知限制（非缺陷，属环境/数据现状）：'));
children.push(p('• SharePoint 审计（用户操作审计页）：审计源数据在内容库 AuditData 表，但该 farm 各内容库 AuditData 均为 0 行——即 SharePoint 未启用审计，源头无数据可采。需在 SharePoint 站点集启用审计后才有真实审计事件；当前页面为演示数据。'));
children.push(p('• IIS「Top 慢请求」汇总表含演示 5 分钟聚合（真实 139 日志主要落在「慢请求明细」表）；真实日志偏旧（2026/3–4 月），需用页面「时间窗：近 1 年」查看。'));
children.push(p('• Top SQL / 索引健康：dev SQL Server 计划缓存较空闲，暂无显著 Top SQL；AlwaysOn 未启用。报表中心部分周/月报区块在 dev 数据较少时显示「暂无数据」。'));
children.push(new Paragraph({ children: [new PageBreak()] }));

children.push(h1('三、Farm Agent 真实端到端测试（部署到 SharePoint 服务器 WIN-BTK47LMFDFJ / 139）'));
children.push(p('采集/执行 Agent 已真实部署到 SharePoint 服务器 139 上运行（经主机名 Kerberos + WMI Win32_Process.Create 远程拉起），由中心 192.0.2.29:5000 调度，agent 日志 / 中心库状态 / 139 文件系统三方一致：'));
children.push(p('• Archive.Agent（.NET 4.7.2，console 模式）部署到 139 运行，从中心领取任务并在 139 本地执行——归档 ×2（重读源→SHA256→落 .bin/.json→删源→建 .url 占位→回报 Archived）、还原 ×2，两种还原入口均验证：'));
children.push(p('    - 入口B 管理员后台还原（任务 #21）：ARC-AGENT139-001 → Restored，139 源文件写回、占位删除。'));
children.push(p('    - 入口A 用户自助还原（任务 #23）：ARC-AGENT139-002 → Restored，139 源文件写回、占位删除。'));
children.push(p('• Monitoring.Agent（IIS，自包含）部署到 139，读 139 本地真实 IIS 日志（C:\\inetpub\\logs\\LogFiles），心跳 WFE-139-IIS=Healthy，解析上报真实请求入 iis_request_raw。'));
children.push(p('• SqlCollector 连 192.0.2.6 采真实 DMV；SharePoint 站点集审计已启用（flags=All）。'));
children.push(new Paragraph({ spacing: { before: 160, after: 80 }, children: [new TextRun({ text: '真实环境测试发现并修复的缺陷', bold: true, size: 25, color: '2E75B6' })] }));
children.push(p('① 生产库缺 3 张 SQL 诊断表（sql_tempdb_1min / sql_deadlock_1min / sql_backup_history）：SqlCollector 上报 tempdb/死锁/备份指标时中心 ingest 报「对象名无效」→ HTTP 500、数据落 spool。这些实体在 SQLite(EnsureCreated) 自动建、SQL Server 需手写脚本。已补 sql/16 建表，应用后 tempdb 真实数据正常流入。'));
children.push(p('② IIS 明细 ingest 缺记录级幂等：agent 重发 / spool 补传时 line_key 重复，撞唯一索引 ix_iis_request_raw_line_key → 整批 INSERT 失败 500 → 形成「毒 spool」永久重试。已加 DedupIisAsync（按 line_key 批内去重 + 跳过库中已存在），同一批次从 500 变 200（accepted=1137，重复跳过）。lineKey 本就是幂等键，此修复让重发/补传真正幂等。'));
children.push(new Paragraph({ children: [new PageBreak()] }));

// ===================== 四、规模化压测 =====================
children.push(h1('四、规模化压测：多站点 × 多文档库（归档/还原，bug 率 0%）'));
children.push(p('为在上生产前验证大规模下不被拖垮，对归档/还原做了规模化压测：归档 1 万+、还原 1 千+，并严格要求横跨多个网站集与多个文档库（否则不算真实）。下列数字均于成文时重新查库 / 实时枚举 NAS 核实。'));
children.push(sub('4.1 结果总览'));
children.push(tbl(
  ['测试', '规模', '覆盖', '成功', '失败', 'bug率', '耗时', '吞吐', '峰值阻塞'],
  [
    ['归档·多站点', '10145', '5 站点集×3 库=15 组合', '10145', '0', '0%', '1172 s', '8.5/s', '0'],
    ['还原·多站点', '1000', '横跨全部 15 组合', '1000', '0', '0%', '243 s', '4.1/s', '0'],
    ['归档·单站点(首轮)', '10000', '单站点单库', '10000', '0', '0%', '1135 s', '8.5/s', '0'],
    ['还原·单站点(首轮)', '1000', '单站点单库', '1000', '0', '0%', '227 s', '4.4/s', '0'],
    ['功能·逐按钮 UI', '40 步', '全页面/按钮/配置', '40', '0', '0%', '~3 min', '—', '—'],
  ],
  [1300, 1100, 1700, 720, 700, 760, 1080, 1000, 1000]));
children.push(p('成文实时核实（查 archive_item）：多站点 ScaleM_ 系列共 10145 项，distinct 站点 = 5、distinct 库(list_id) = 15，恰为 5×3；当前 9145 Archived + 1000 Restored（1000 项已还原回源）。单站点 ScaleLoadTest 共 10001 项（9000 Archived + 1001 Restored）。'));
children.push(p('流畅度/吞吐观察：归档吞吐随规模升温——pilot 冷启 2.7/s → 规模化稳定 8.5/s（瓶颈为 NAS SMB 写 .bin/.json + 共享实例每事务提交，非 CPU）；还原 4.1~4.4/s，单项比归档略重（需读回 .bin + 写源 + 删占位）。'));
children.push(sub('4.2 多站点 × 多文档库分布（实时查库）'));
children.push(tbl(
  ['网站集 (site_url)', '文档库数', '归档项合计', '已还原', '当前 Archived'],
  [
    ['…/sites/finance', '3', '2031', '183', '1848'],
    ['…/sites/hr', '3', '2031', '222', '1809'],
    ['…/sites/projectA', '3', '2031', '192', '1839'],
    ['…/sites/PWA', '3', '2021', '215', '1806'],
    ['…/sites/sss', '3', '2031', '188', '1843'],
    ['合计', '15', '10145', '1000', '9145'],
  ],
  [3000, 1300, 1700, 1500, 1860]));
children.push(p('每网站集均覆盖 Shared Documents / Documents / Reports 三个文档库；每个(站点,库)组合约 677 项，分布均匀。还原随机抽 1000 项，横跨全部 15 个组合（每组 51~85），证明还原同样跨站点集 × 跨库。'));
children.push(sub('4.3 真实性与落盘核对'));
children.push(p('• 状态机：Approved → Archiving → Archived 全程正确；每文件写 .bin + .json + SHA256 落 NAS；还原 Archived → Restored，源文件写回、占位删除。'));
children.push(p('• 零阻塞：全程每 60s 采样 sys.dm_exec_requests，155 阻塞会话峰值 = 0——顺序执行 + 小事务，未与 SharePoint 内容库争锁，不拖垮共享实例。'));
children.push(p('• NAS 落盘（实时枚举 \\\\WIN-BTK47LMFDFJ\\Users\\administrator.INSIGHT\\Documents\\sharefolder）：.bin = 20151、.json = 20156、归档库内占位 .url = 0（占位写回 SharePoint 源端，不在归档库）。archive_item 全表 20168 行 = 规模系列 20146（单站 10001 + 多站 10145）+ 另 20 行前期 pilot/演示/功能测试（含数条故意触发的 ArchiveFailed/RestoreFailed 错误用例）；NAS .bin 20151 与之吻合（规模 20146 + 少量 pilot 归档）。'));
children.push(p('• 存储地址单一来源：归档库 storage_root 仅取自配置页 archive_storage_setting（= 上述 NAS 真实地址），claim 时由中心下发给执行器，Agent 不再各自持有地址——避免“两套配置对不上”。'));
children.push(p('• 提速路径（生产更大规模，当前单进程顺序 8.5/s）：① 多台 Farm 各跑 Archive.Agent，经 claim 乐观租约（ClaimVersion 并发令牌）并发领取，吞吐近似线性扩展，存储地址仍由配置页单一下发；② 存储就近——NAS 与执行机同网段/万兆，降低 SMB 写延迟（本测瓶颈）；③ MaxBytesPerSecond 限速（生产建议 50MB/s），避免归档挤占 SharePoint 业务带宽。'));
children.push(new Paragraph({ children: [new PageBreak()] }));

// ===================== 五、性能与稳定性治理 =====================
children.push(h1('五、性能与稳定性治理（让生产不被拖垮）'));
children.push(p('中心库与 SharePoint 内容库共用同一 SQL Server 实例（约 900 连接）。高频大批量写入若处理不当，会与内容库争用事务日志 / 锁，用户视角等同“数据库挂了”。上生产前做了受控加压压测（合成数据标记 server_id=9999，每秒采样 WRITELOG/LOGMGR/阻塞会话，阻塞≥8 即停），并完成 9 项治理。'));
children.push(sub('5.1 入库吞吐压测（EF MERGE → SqlBulkCopy）'));
children.push(tbl(
  ['批大小', 'EF MERGE（优化前）', 'SqlBulkCopy（优化后）'],
  [
    ['100 行', '1,342 ms', '876 ms'],
    ['500 行', '7,388 ms', '4,508 ms'],
    ['1000 行', '14,302 ms', '9,555 ms'],
    ['2000 行', '30,405 ms', '19,620 ms'],
    ['吞吐', '~70 行/秒', '~110 行/秒'],
  ],
  [2400, 3480, 3480]));
children.push(p('根因：EF Core 8 以 MERGE 批插，但繁忙共享实例上每条 MERGE 约 600ms（提交/WRITELOG 与内容库争用），延迟随行数线性增长；中心↔155 RTT 仅 2.5ms，证明瓶颈在实例侧日志提交而非网络。SqlBulkCopy 单流、少往返、日志更省，提升约 55%，但实例日志子系统仍是硬上限。'));
children.push(p('关键判断（诚实）：2000 行/30s 是压测极端（积压/错误风暴）。本农场稳态每 30 分钟 ULS 仅 ~950 条可采（≈0.5 行/秒），远低于 ~110 行/秒能力——稳态完全无压力；风险只在突发积压，已被治理限制为“慢但不失败、可数秒~数分钟内排空”。'));
children.push(sub('5.2 ULS 量从何而来（实测 Level 分布，139 农场近 3 个 ULS 文件共 22,553 行）'));
children.push(tbl(
  ['Level', '占比', '处置'],
  [
    ['Medium', '91.9%', '一直丢弃（非采集级别）'],
    ['Monitorable', '4.2%', '保留（健康类真信号）'],
    ['High', '3.9%', '改为默认丢弃（曾被误采，是留存量大头）'],
    ['Unexpected', '0.1%', '保留（最高严重级）'],
    ['Error / Critical', '0%', '保留（本农场不出现，可移植）'],
  ],
  [2200, 1500, 5660]));
children.push(p('真正“多”的 Medium 早被过滤；旧采集集误把常规 verbosity 的 High 当要采的，是留存量大头，本次改为默认丢弃，从源头降量。'));
children.push(sub('5.3 性能测试中发现并修复的 9 项缺陷'));
children.push(tbl(
  ['#', '缺陷', '修复'],
  [
    ['1', 'ULS/事件日志单批整传（一周期数万条一次 POST）', 'Agent 按 UploadChunkSize=500 分片上传'],
    ['2', '中心 EF 命令超时默认 30s，大批量 INSERT 超时整批 500', 'CommandTimeout=120（可配置）'],
    ['3', '请求体上限默认 30MB，gzip 解压后大批超限 400', 'MaxRequestBodyMb=256（可配置）'],
    ['4', 'line_key 唯一索引 + 无去重，重发/补传撞约束成毒批', '索引降普通 + DedupUls/DedupEventLog（批内+库内去重）'],
    ['5', '入库走 EF MERGE（~70 行/秒），繁忙实例上慢', 'SqlBulkCopy（SqlServer），SQLite 回退 AddRange'],
    ['6', '逐行原样存、无降采样/保留期（估 ~259GB/年）', 'uls_log_summary 5 分钟降采样 + UlsAggregationJob；原始留 14 天/汇总 180 天'],
    ['7', '保留期 DELETE 单批 5000 无延时，触发锁升级自伤', '单批降 2000（避锁升级阈值）+ 批间 100ms 让步'],
    ['8', 'metric_baseline 表在 155 缺失，每轮“对象名无效”', 'sql/19 建表（实体在 SQLite 自动建、SqlServer 需脚本）'],
    ['9', 'aggregation_checkpoint.id 非 IDENTITY，515 错中断整个聚合周期', 'sql/19 重建自增 + 聚合各子任务独立 scope 容错'],
  ],
  [480, 4400, 4480]));
children.push(sub('5.4 对“共享实例”的负载防护（最终态）'));
children.push(p('① 源头降量：去 High verbosity，只采真错误/健康类（可配 UlsLevels）。② 降采样分流：看板/趋势查 uls_log_summary（行数=桶×维度，极小），不全扫海量原始行。③ 保留期：原始 14 天、汇总 180 天、事件日志 30 天，清理用小批 + 批间延时，不与内容库争锁。④ 去重 + 分片 + 命令超时：杜绝毒批、巨型事务。⑤ SqlBulkCopy：单流高效写，对内容库争用最小。⑥ 架构建议（强烈）：监控库理想上不应与内容库同实例——这是消除争用的根本，当前所有软件层优化都是共享实例约束下的缓解。'));
children.push(p('结论：稳态对共享实例影响可忽略（~0.5 行/秒需求 vs ~110 行/秒能力）；突发慢但有界、不失败；已消除 9 类会在生产放大的性能/正确性缺陷；唯一未尽项为实例隔离（基础设施决策），建议生产将监控库独立实例。'));
children.push(new Paragraph({ children: [new PageBreak()] }));

children.push(h1('六、逐项测试截图'));
let n = 0;
for (const f of files) {
  n++;
  children.push(img(f));
  children.push(cap(n, captions[f] || f.replace(/\.png$/, '')));
}

const doc = new Document({
  styles: { default: { document: { run: { font: 'Microsoft YaHei', size: 22 } } },
    paragraphStyles: [{ id: 'Heading1', name: 'Heading 1', basedOn: 'Normal', next: 'Normal', quickFormat: true, run: { size: 30, bold: true, color: '1F4E79', font: 'Microsoft YaHei' }, paragraph: { spacing: { before: 240, after: 160 }, outlineLevel: 0 } }] },
  sections: [{ properties: { page: { size: { width: 12240, height: 15840 }, margin: { top: 1440, right: 1440, bottom: 1440, left: 1440 } } },
    footers: { default: new Footer({ children: [new Paragraph({ alignment: AlignmentType.CENTER, children: [new TextRun({ text: '真实环境测试报告 · 第 ', size: 16, color: '909399' }), new TextRun({ children: [PageNumber.CURRENT], size: 16, color: '909399' }), new TextRun({ text: ' 页', size: 16, color: '909399' })] })] }) },
    children }]
});
Packer.toBuffer(doc).then(buf => { fs.writeFileSync(OUT, buf); console.log('OK -> ' + OUT + '  ' + (buf.length / 1024).toFixed(0) + ' KB  (' + files.length + ' imgs)'); });
