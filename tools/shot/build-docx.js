// 生成《产品功能与部署说明》Word（含真实运行截图）。
const fs = require('fs');
const path = require('path');
const ROOT = 'D:/code/SharePointMonitoring';
const {
  Document, Packer, Paragraph, TextRun, Table, TableRow, TableCell, ImageRun,
  AlignmentType, LevelFormat, HeadingLevel, BorderStyle, WidthType, ShadingType,
  TableOfContents, PageBreak, Footer, PageNumber
} = require(ROOT + '/tools/shot/node_modules/docx');
const SHOTS = ROOT + '/docs/images/shots';
const OUT = ROOT + '/docs/功能介绍.docx';
const CW = 9360;
function h1(t){return new Paragraph({heading:HeadingLevel.HEADING_1,children:[new TextRun(t)]});}
function h2(t){return new Paragraph({heading:HeadingLevel.HEADING_2,children:[new TextRun(t)]});}
function h3(t){return new Paragraph({heading:HeadingLevel.HEADING_3,children:[new TextRun(t)]});}
function runs(t){const o=[];String(t).split('**').forEach((s,i)=>{if(s)o.push(new TextRun({text:s,bold:i%2===1}));});return o.length?o:[new TextRun(String(t))];}
function p(t){return new Paragraph({spacing:{after:130,line:312},children:runs(t)});}
function bullet(t){return new Paragraph({numbering:{reference:'b',level:0},spacing:{after:60,line:300},children:runs(t)});}
function step(t){return new Paragraph({numbering:{reference:'s',level:0},spacing:{after:60,line:300},children:runs(t)});}
function pb(){return new Paragraph({children:[new PageBreak()]});}
function note(l,t){return new Paragraph({spacing:{before:100,after:150,line:300},shading:{fill:'F2F4F7',type:ShadingType.CLEAR},border:{left:{style:BorderStyle.SINGLE,size:20,color:'8A94A6',space:10}},children:[new TextRun({text:l+'　',bold:true,color:'5A6B80'}),...runs(t)]});}
function pngSize(b){return (b.length>=24&&b[0]===0x89&&b[1]===0x50)?{w:b.readUInt32BE(16),h:b.readUInt32BE(20)}:{w:1600,h:1000};}
function img(file,w,maxH){w=w||660;maxH=maxH||900;const d=fs.readFileSync(path.join(SHOTS,file));const s=pngSize(d);let dw=w,dh=Math.round(w*s.h/s.w);if(dh>maxH){dh=maxH;dw=Math.round(maxH*s.w/s.h);}return new Paragraph({alignment:AlignmentType.CENTER,spacing:{before:100,after:40},children:[new ImageRun({type:'png',data:d,transformation:{width:dw,height:dh},altText:{title:file,description:file,name:file},border:{color:'D0D5DD',style:BorderStyle.SINGLE,size:4}})]});}
let figNo=0;
function cap(t){return new Paragraph({alignment:AlignmentType.CENTER,spacing:{after:220},children:[new TextRun({text:'图 '+(++figNo)+'　'+t,size:18,color:'909399'})]});}
const cbd={style:BorderStyle.SINGLE,size:2,color:'C8CDD6'};const borders={top:cbd,bottom:cbd,left:cbd,right:cbd};
function tc(text,w,head){return new TableCell({borders,width:{size:w,type:WidthType.DXA},shading:head?{fill:'E7ECF3',type:ShadingType.CLEAR}:undefined,margins:{top:60,bottom:60,left:110,right:110},children:[new Paragraph({spacing:{after:0},children:[new TextRun({text:String(text),bold:!!head,size:19})]})]});}
function table(rows,widths){return new Table({width:{size:CW,type:WidthType.DXA},columnWidths:widths,rows:rows.map((r,ri)=>new TableRow({tableHeader:ri===0,children:r.map((c,ci)=>tc(c,widths[ci],ri===0))}))});}
const children=[];
function fig(file,title,w,maxH){const fp=path.join(SHOTS,file);if(fs.existsSync(fp)&&fs.statSync(fp).size>20000){children.push(img(file,w,maxH));children.push(cap(title));}}

children.push(new Paragraph({spacing:{before:2600},alignment:AlignmentType.CENTER,children:[new TextRun({text:'SharePoint 2019 监测预警与冷数据归档系统',bold:true,size:48,color:'1F4E79'})]}));
children.push(new Paragraph({alignment:AlignmentType.CENTER,spacing:{before:220},children:[new TextRun({text:'产品功能与部署说明',bold:true,size:36,color:'303133'})]}));
children.push(new Paragraph({alignment:AlignmentType.CENTER,spacing:{before:240},children:[new TextRun({text:'监测 · 预警 · 容量决策 · 用户行为审计 · 冷数据归档',size:22,color:'5A6B80'})]}));
children.push(new Paragraph({alignment:AlignmentType.CENTER,spacing:{before:1600},children:[new TextRun({text:'文档内插图为系统真实运行界面截图',size:20,color:'909399'})]}));
children.push(pb());
children.push(new Paragraph({spacing:{after:160},children:[new TextRun({text:'目　录',bold:true,size:30,color:'1F4E79'})]}));
children.push(new TableOfContents('目录',{hyperlink:true,headingStyleRange:'1-2'}));
children.push(pb());

children.push(h1('1　产品概述'));
children.push(p('本系统面向 SharePoint 2019 本地部署农场，提供从性能监测、预警响应、容量与拆分决策、用户行为审计到冷数据归档的一体化运维能力。系统对生产环境只读、最小侵入，不修改业务数据库；针对高峰可达数 GB/天的 IIS 日志与海量审计数据，采用边采边聚与分级保留的治理策略，保证长期运行下存储占用平稳可控。'));
children.push(h2('1.1　总体特性'));
children.push(table([['维度','说明'],['产品定位','SharePoint 2019 农场的监测预警、分站点部署决策与冷数据归档一体化平台'],['总体架构','采集层（生产侧 Agent）→ 中心层（监控服务器）→ 展示层（Web 看板），三层解耦'],['技术栈','后端 .NET 8（ASP.NET Core + Worker）；采集/执行组件 .NET 8 与 .NET Framework 4.7.2；前端 Vue 3 + Element Plus + ECharts'],['数据库','生产使用 SQL Server；监控库与业务内容库相互独立'],['部署形态','中心服务部署于监控服务器；IIS 与归档采集组件部署于 SharePoint 农场服务器']],[1800,7560]));
children.push(h2('1.2　核心能力一览'));
children.push(bullet('**性能监测**：IIS/API 请求、SQL DMV（连接、阻塞、等待、文件 I/O、TempDB）、ULS 日志、性能计数器、事件日志、应用池与服务状态。'));
children.push(bullet('**预警响应**：固定阈值与同时段基线双轨规则、状态机（持续判定、静默去重、恢复确认、自动恢复）、维护窗口静默、分级升级、MTTA/MTTR 统计、邮件通知。'));
children.push(bullet('**SQL 深度诊断**：Top SQL（按 query_hash 聚合资源消耗）与执行计划、索引与统计信息健康、AlwaysOn 可用性组副本状态。'));
children.push(bullet('**容量与拆分决策**：站点多维风险评分、容量增长预测（线性回归与到顶天数）、拆库/独立 Web 应用/优先归档建议。'));
children.push(bullet('**用户行为审计**：写/删/权限操作逐条留存；读取按用户、文档、天聚合计数，海量访问下不膨胀。'));
children.push(bullet('**冷数据归档**：候选扫描、审批、流式归档与还原，全程 SHA256 校验、占位快捷方式、校验通过前绝不删源；支持静态加密、保留到期处置、单实例去重、本地与 Azure Blob 存储后端。'));
children.push(bullet('**邮件通知**：SMTP 与收件人在页面集中配置、即时生效；覆盖预警、归档失败、保留到期、后台任务失败、每日健康摘要，并留存逐封发送记录。'));
children.push(pb());

children.push(h1('2　系统架构与部署拓扑'));
children.push(h2('2.1　三层架构'));
children.push(bullet('**采集层**：部署在 SharePoint 农场各服务器上的轻量 Agent，以及部署在监控服务器上远程读取 SQL DMV 的采集器。负责采集原始指标与日志，本地缓存补传，按 Token 鉴权上报中心。'));
children.push(bullet('**中心层**：监控服务器上的中心服务，包含 API、Worker、SQL 采集器，统一连接监控用 SQL Server。'));
children.push(bullet('**展示层**：Vue 3 单页应用（看板），经中心 API 提供数据，供运维人员查看与操作。'));
children.push(h2('2.2　组件与部署位置'));
children.push(table([['组件','部署位置','职责'],['中心 API（Monitoring.Api）','监控服务器','接收上报；对外提供看板数据与预警/归档/通知等操作接口'],['中心 Worker（Monitoring.Worker）','监控服务器','定时聚合、预警评估、评分与容量预测、归档候选扫描、保留到期处置、每日摘要'],['SQL 采集器（Monitoring.SqlCollector）','监控服务器','远程只读查询被监控 SQL Server 的 DMV，上报中心'],['IIS/性能采集 Agent（Monitoring.Agent）','各 SharePoint 服务器','采集 IIS 日志、ULS、性能计数器、事件日志、应用池与服务状态'],['归档执行 Agent（Archive.Agent）','SharePoint 农场服务器','从中心领取归档/还原任务并在 Farm 侧执行'],['Web 看板（前端）','监控服务器 / IIS 静态托管','运维人员的操作与查看界面']],[2600,2600,4160]));
children.push(note('说明','中心服务永远连接 SQL Server，不使用 SQLite 作为运行库；缺少有效连接配置时会拒绝启动。详见第 5 章。'));
children.push(pb());

children.push(h1('3　功能模块'));
children.push(p('本章按看板模块逐一说明功能与典型操作。各界面截图均取自系统真实运行环境。'));
children.push(h2('3.1　运维总览'));
children.push(p('打开即可掌握农场整体健康状况。'));
children.push(bullet('顶部统计：红色预警数、黄色预警数、WFE 节点数、服务器总数。'));
children.push(bullet('Top 风险站点：按风险评分排名的横向柱状图，定位最需治理的站点集。'));
children.push(bullet('服务器健康：各 WFE / APP / SQL / 监控节点的在线状态。'));
children.push(bullet('Top 风险 Content DB：当前容量、90 天预测、风险等级。'));
children.push(bullet('Top 慢请求：按 P95 排序的高耗时请求，可下钻至 IIS 分析查看逐条明细。'));
fig('overview.png','运维总览');
children.push(p('页面路径：#/overview'));
children.push(h2('3.2　站点决策中心'));
children.push(p('以数据支撑哪个站点应治理、应拆分、应归档的决策。'));
children.push(bullet('站点列表：每个站点的容量、30 天增长、风险评分与当前建议，支持过滤与分页。'));
children.push(bullet('站点详情：七维风险评分（容量、增长、访问、慢请求、SQL 压力、运维、治理），每一维可展开查看评分依据，并显示风险历史趋势与容量预测。'));
fig('sites.png','站点决策中心');
fig('site-detail.png','站点详情（评分可追溯）');
children.push(p('页面路径：#/sites、#/sites/{id}'));
children.push(h2('3.3　IIS / API 分析'));
children.push(p('定位谁在拖慢系统、慢在哪个页面或接口、是哪个用户的哪次请求。'));
children.push(bullet('Top 慢请求：按 P95 排序，关联真实站点 URL。'));
children.push(bullet('慢请求明细：时间、耗时、用户、客户端 IP、完整 URL、状态码。'));
children.push(bullet('请求分类与动作识别：页面 / REST / CSOM / 搜索 / 文档 / 静态等类型，以及下载、上传、删除等动作。'));
children.push(bullet('多站点采集：递归扫描 IIS 日志父目录下全部站点（W3SVC*），按主机名与最长路径前缀归属到对应站点集。'));
fig('iis.png','IIS / API 分析');
children.push(p('页面路径：#/iis'));
children.push(h2('3.4　SQL 压力分析'));
children.push(p('透视 SharePoint 背后的 SQL Server 运行状况。'));
children.push(bullet('瞬时压力：活跃连接数、活跃请求与阻塞链、Top 等待类型、文件读写延迟。'));
children.push(bullet('Top SQL：按累计 CPU 以 query_hash 聚合，并捕获执行计划。'));
children.push(bullet('索引与统计信息健康：缺失索引收益排名、碎片率、过期统计信息。'));
children.push(bullet('AlwaysOn 可用性组：副本状态、同步健康、send/redo 队列。'));
fig('sql.png','SQL 压力分析');
children.push(p('页面路径：#/sql'));
children.push(h2('3.5　预警中心'));
children.push(p('保证该响应时才响应：减少误报、避免漏报、形成闭环。'));
children.push(bullet('SLA 概览：近 30 天预警事件数、已确认、已恢复、MTTA、MTTR（含 P90）。'));
children.push(bullet('预警列表：等级、规则、对象、当前值、阈值、状态、最近触发；支持确认、关闭、过滤与分页。'));
children.push(bullet('状态机：持续 N 分钟才触发、静默去重、连续 N 周期确认恢复后自动转为已恢复并发恢复通知。'));
children.push(bullet('维护窗口静默、临时静默、未确认升级二线、邮件通知。'));
fig('alerts.png','预警中心');
children.push(h3('确认 / 关闭 / 自动恢复的含义'));
children.push(bullet('**确认**：值班人员标记已知悉并处理中。系统记录确认时间（用于 MTTA 统计）与备注，提示同事已有人接手。确认不等于问题已解决，预警仍计为活跃。'));
children.push(bullet('**关闭**：人工标记此预警已处理完毕。'));
children.push(bullet('**自动恢复**：指标回落正常时，系统自动将预警转为已恢复，无需人工关闭。'));
children.push(p('页面路径：#/alerts；规则阈值在 #/rules 配置，邮件通知在 #/notification 配置。'));
children.push(h2('3.6　用户操作审计'));
children.push(p('回答谁、何时、对哪个文档、做了什么，可追溯、可取证。仅系统管理员可访问。'));
children.push(bullet('统计：审计事件总数、活跃操作用户、敏感事件（删除/权限变更）数量。'));
children.push(bullet('文档访问热度（View 聚合）：热门文档与活跃用户排名。'));
children.push(bullet('敏感操作流与操作明细：可按用户、动作、文档、时间过滤。'));
children.push(bullet('写/删/权限等关键操作逐条全量留存；读取按用户、文档、天聚合，海量访问下不膨胀。'));
fig('user-audit.png','用户操作审计');
children.push(p('页面路径：#/user-audit'));
children.push(note('前提','SharePoint 审计数据来源于站点集审计日志，需先在对应站点集启用审计并勾选事件，归档执行 Agent 才能采集到真实审计事件。'));
children.push(pb());
children.push(h2('3.7　归档与还原'));
children.push(p('自动识别冷数据、安全归档以释放生产存储、需要时一键取回。归档页分为四个区域：顶部存储信息条、成效统计、归档策略、归档项列表。'));
fig('archive.png','归档与还原');
children.push(p('页面路径：#/archive'));
children.push(h3('3.7.1　配置存储'));
children.push(p('存储后端、存储根目录（或 Azure 容器）、用户还原入口地址以配置页存储设置为单一来源，覆盖服务端默认配置。点击信息条右侧编辑存储设置在线修改：'));
children.push(table([['项','说明'],['存储后端','Local（本地 / NAS / SMB 目录）或 AzureBlob（云对象存储）'],['存储根目录','Local 后端的归档根目录；每个文件存为 {归档ID}.bin 与 {归档ID}.json'],['Azure 容器','AzureBlob 后端的容器名（连接串为机密，仅服务端配置）'],['静态加密','服务端配置密钥后自动启用 AES-256-CBC，落盘即为密文；密钥不在页面显示或修改'],['用户还原入口','占位快捷方式指向的还原页基址']],[1900,7460]));
fig('archive-storage-settings.png','存储设置（在线编辑）',460);
children.push(note('安全约束','加密密钥仅在服务端配置，页面不显示、不可改；存储后端与根目录变更在中心服务重启后生效，用户还原入口地址即时生效。归档执行 Agent 不再各自配置存储地址，而是在领取任务时由中心统一下发。'));
children.push(p('当存储根目录使用 UNC 共享路径时，应只将该共享读写权限授予运行归档的专用服务账号，按最小权限锁定，不要对全体用户开放；建议同时启用静态加密作为纵深防御。'));
children.push(h3('3.7.2　新建归档策略'));
children.push(p('归档由策略驱动。策略定义哪些文件属于冷数据、是否需要审批、保留多久。在归档策略区域点击新建归档策略，在弹出表单中填写：'));
fig('archive-policy-dialog.png','新建 / 编辑归档策略',460);
children.push(table([['字段','含义'],['策略名称','标识，如财务站点冷数据归档'],['站点范围','作用的站点集 URL'],['文件夹','限定子目录，留空表示整站'],['最后修改天数','超过该天数未修改才视为冷数据，如 180'],['最小大小(MB)','只归档大于该值的文件，优先归大文件更省空间'],['包含扩展名 / 排除路径','精细化范围控制'],['是否需审批','是表示归档前需人工审批（推荐）'],['保留期 / 到期处置','归档后保留天数；到期是仅标记还是自动删除（默认仅标记，需再审批）']],[2300,7060]));
children.push(h3('3.7.3　归档操作步骤'));
children.push(step('在归档策略行点击扫描候选。系统按策略条件扫描，将命中文件登记为候选状态，并自动排除签出、锁定、记录、法务保全、IRM 等受保护文件。'));
children.push(step('在归档项列表对候选项点击审批（或勾选多项后批量审批），状态变为已审批。'));
children.push(step('对已审批项点击归档（或批量归档）。系统执行并实时回写状态，成功后状态变为已归档并显示 SHA256。'));
children.push(p('三种归档模式（策略级，可按站点分别设置）：'));
children.push(bullet('**人工审批**（默认）：扫描、候选、人工审批、人工归档，删源前始终有人把关。'));
children.push(bullet('**免审批**：策略关闭归档前需审批后，扫描命中即已审批，归档仍由人工触发。'));
children.push(bullet('**自动归档**：策略开启自动归档（隐含免审批），后台按间隔自动完成扫描、归档、删源。护栏包括每轮限额、保护文件排除、SHA256 校验通过后才删源、全程写审计。'));
children.push(note('执行安全准则','重新读取源文件确认未变，流式拷贝到存储并计算 SHA256，可选加密，提交，重读已提交文件二次校验 SHA256，写元数据清单，在原位创建占位快捷方式，确认占位成功后才删除源文件。任一步失败均保留源文件；重复归档同一项幂等、不产生多副本。'));
children.push(h3('3.7.4　还原操作步骤'));
children.push(p('提供两种还原入口：最终用户自助还原（在文档库点击占位快捷方式打开还原页），管理员后台还原（在归档项列表对已归档项点击还原）。两种入口流程一致：'));
fig('restore-portal.png','最终用户自助还原页');
children.push(step('权限校验：校验当前用户对目标库的访问权限，无权限直接拒绝。'));
children.push(step('完整性校验：读取归档文件与清单，重算 SHA256 比对，不匹配则阻止还原。'));
children.push(step('冲突处理：原路径已存在同名文件时，按重命名 / 覆盖 / 报错模式处理。'));
children.push(step('写回与清理：流式写回原文档库，删除占位快捷方式，状态变为已还原。'));
children.push(pb());
children.push(h2('3.8　报表中心'));
children.push(p('提供日报、周报、月报与分站点拆分报告。'));
children.push(bullet('日报（容量与预警概况）、周报（趋势折线）、月报（容量规划）、站点拆分建议汇总。'));
fig('reports.png','报表中心');
children.push(p('页面路径：#/reports'));
children.push(h2('3.9　规则配置'));
children.push(p('内置二十余条预警规则，覆盖容量、性能、SQL、健康、Agent 失联等维度，可在线调整阈值、持续时间与启停。修改需系统管理员权限并写入审计。'));
fig('rules.png','规则配置');
children.push(p('页面路径：#/rules'));
children.push(h2('3.10　通知设置（邮件告警）'));
children.push(p('邮件告警在此集中配置，修改后即时生效、无需重启中心服务，并可一键发送测试邮件验证 SMTP 连通性。配置存入数据库、覆盖服务端默认值。'));
fig('notification.png','通知设置（邮件告警）');
children.push(bullet('可配置项：启用开关、SMTP 主机/端口/SSL、账号与密码、发件人地址与名称、平台链接、收件人列表（邮箱、显示名、最低等级、对象过滤、升级分钟）。'));
children.push(bullet('密码只读掩码、不回显，保存时留空表示保留原密码。'));
children.push(bullet('收件人路由：按最低等级（黄/红）与对象过滤（站点/数据库/服务器/全部）分发；升级分钟大于 0 表示预警持续未恢复达该时长才通知此人。'));
children.push(bullet('发送记录：每封邮件（含失败）逐收件人留存，可在页面查看时间、类型、等级、收件人、主题、结果与错误。'));
children.push(p('邮件覆盖范围：'));
children.push(table([['类别','事件'],['预警规则','新预警与恢复通知（IIS/SQL/容量/服务器/健康/Agent 失联等）'],['归档/还原失败','SHA256 校验失败、删源或占位失败、还原校验失败、权限拒绝等终态失败'],['保留到期','每日提醒：本轮到期数与当前待审批处置积压'],['后台任务失败','聚合、回补、清理、候选扫描等失败（同任务限频，避免刷屏）'],['每日健康摘要','红黄预警数、近 24 小时新增与恢复、归档成效与待处置']],[2000,7360]));
children.push(note('默认状态','SMTP 默认关闭；需在本页填写真实 SMTP 主机、端口、账号与收件人并开启后，系统才会真正发送邮件。'));
children.push(p('页面路径：#/notification'));
children.push(h2('3.11　Agent 管理'));
children.push(p('查看各采集与执行 Agent 的在线状态、版本与最近心跳；失联时自动产生告警。'));
fig('agents.png','Agent 管理');
children.push(p('页面路径：#/agents'));
children.push(pb());

children.push(h1('4　采集与执行组件部署指南'));
children.push(p('本章给出三类组件的部署方法。所有组件均通过 HTTP/HTTPS 上报中心，使用中心签发的 Token 鉴权；上报失败时本地缓存，中心恢复后自动补传。'));
children.push(note('通用前提','各组件需能访问中心 API 地址；在中心为每个 Agent 签发独立 Token，替换演示用的 demo-agent-token；首次接入时由中心分配节点主键。'));
children.push(h2('4.1　IIS / 性能采集 Agent（Monitoring.Agent）'));
children.push(p('部署在每台需要监测的 SharePoint 服务器上，采集 IIS 日志、ULS 日志、性能计数器、Windows 事件日志、应用池与关键服务状态。基于 .NET 8，自包含发布，可直接运行或注册为 Windows 服务。'));
children.push(h3('部署步骤'));
children.push(step('将发布产物复制到目标服务器目录，例如 C:\\MonAgent。'));
children.push(step('编辑 appsettings.json 中的配置项，至少设置 CenterBaseUrl、Token、ServerId、ServerRole、IisLogDirectory。'));
children.push(step('以具备读取 IIS 日志与 SharePoint LOGS 目录权限的账号运行；先用控制台方式验证心跳，再注册为 Windows 服务长期运行。'));
children.push(h3('主要配置项'));
children.push(table([['配置项','默认值','说明'],['CenterBaseUrl','http://localhost:5000','中心 API 基地址'],['Token','(必改)','中心签发的 Agent Token'],['ServerId / ServerRole','1 / WFE','服务器节点主键与角色'],['IisLogDirectory','C:\\inetpub\\logs\\LogFiles','IIS 日志目录，建议指到父目录配合递归'],['IisLogRecursive','true','递归采集父目录下全部站点（W3SVC*）'],['UlsLogDirectory','(空)','SharePoint LOGS 目录；留空表示不采集 ULS'],['UlsLevels','Unexpected/Critical/Error/Monitorable','采集的 ULS 级别（其余在源头丢弃以降量）'],['CollectIntervalSeconds / HeartbeatIntervalSeconds','60 / 60','采集与心跳间隔（秒）'],['UploadChunkSize','500','单次上传最大条数（分片，避免大批失败）'],['MaskSensitiveData','false','是否对用户名/IP/查询串脱敏（内网默认明文便于定位）']],[3000,2400,3960]));
children.push(note('资源占用','采用字节级增量读取、低频采集与可选本地预聚合，单机资源占用很低，对 SharePoint 业务无明显影响。'));
children.push(h2('4.2　归档执行 Agent（Archive.Agent）'));
children.push(p('部署在具备 SharePoint 服务端对象模型（SOM）访问能力的农场服务器上，从中心领取归档/还原任务并在 Farm 侧执行。基于 .NET Framework 4.7.2，控制台方式运行（也可注册为服务）。'));
children.push(h3('部署步骤'));
children.push(step('将发布产物复制到目标服务器目录，例如 C:\\ArchiveAgent。'));
children.push(step('编辑同目录的 archiveagent.config.json，设置 AgentId、CenterBaseUrl、Token、FarmId。'));
children.push(step('以具备读写目标文档库与归档存储目录权限的专用服务账号运行 Archive.Agent.exe（控制台模式）。'));
children.push(step('在中心 Agent 管理页确认上线；首次可在归档页发起一次任务做端到端验证。'));
children.push(h3('主要配置项'));
children.push(table([['配置项','默认值','说明'],['AgentId','ARCHIVE-AGENT-01','Agent 标识'],['CenterBaseUrl','http://localhost:5000','中心 API 基地址'],['Token','(必改)','中心签发的 Agent Token'],['FarmId','SP2019-FARM-01','所属农场标识，写入归档项元数据'],['PollIntervalSeconds / LeaseSeconds','15 / 300','领取任务轮询间隔与任务租约时长（秒）'],['MaxBytesPerSecond','0','归档限速（字节/秒），0 表示不限速'],['MaxRetries','3','任务失败重试次数'],['EnableAuditCollection / AuditSiteUrls','false / (空)','是否采集 SharePoint 审计及目标站点集列表']],[3000,2400,3960]));
children.push(note('存储地址单一来源','归档存储根目录与后端不在本组件配置，而是由中心存储设置统一下发（随每次领取任务返回），存储位置只有一处真相源。'));
children.push(h2('4.3　SQL 采集器（Monitoring.SqlCollector）'));
children.push(p('部署在监控服务器上，远程只读查询被监控 SQL Server 的动态管理视图（DMV），上报连接、阻塞、等待、文件 I/O、TempDB、Top SQL、索引健康、AlwaysOn 等指标。基于 .NET 8。'));
children.push(h3('部署步骤'));
children.push(step('为采集准备一个对被监控实例具备 VIEW SERVER STATE 等只读权限的登录账号。'));
children.push(step('在 appsettings.json 的 SqlCollector 节配置 ConnectionString（只读）、CenterBaseUrl、Token、SqlServerId。'));
children.push(step('运行 Monitoring.SqlCollector.exe，确认中心 SQL 压力页出现真实 DMV 数据。'));
children.push(h3('主要配置项'));
children.push(table([['配置项','默认值','说明'],['ConnectionString','(必填)','被监控 SQL Server 的只读连接串；留空则空转'],['CenterBaseUrl / Token','http://localhost:5000 / (必改)','中心地址与 Token'],['SqlServerId','4','中心分配的 SQL 节点主键'],['IntervalSeconds / QueryTimeoutSeconds','60 / 10','采集间隔与单条 DMV 查询超时（秒）'],['TopQueryEveryNCycles / TopQueryCount','30 / 20','Top SQL 采集频率与取前 N 条'],['IndexHealthEveryNCycles','120','索引/统计信息健康采集频率（较低频）'],['AgEveryNCycles / BackupEveryNCycles','5 / 60','AlwaysOn 与备份历史采集频率（周期数）']],[3000,2400,3960]));
children.push(note('对生产影响','采集为只读 DMV 查询，重查询采用低频，单条查询设超时，对被监控实例影响可控。'));
children.push(pb());

children.push(h1('5　运行环境与数据库'));
children.push(h2('5.1　运行环境'));
children.push(bullet('中心服务器：.NET 8 运行时；可访问监控用 SQL Server；对外提供 API 与 Web 看板。'));
children.push(bullet('数据库：SQL Server（监控库与业务内容库相互独立）。建议监控库使用独立实例，以避免与内容库争用事务日志与锁。'));
children.push(bullet('SharePoint 服务器：用于部署 IIS/性能采集与归档执行组件，需相应的日志读取与文档库读写权限。'));
children.push(h2('5.2　数据库连接约束'));
children.push(p('中心服务（API 与 Worker）永远只连接 SQL Server，不使用 SQLite 作为运行库：未显式配置连接串时直接拒绝启动、不回退本地库；非开发环境若解析为 SQLite 则拒绝启动；应从组件所在目录启动（或显式指定内容根目录），以确保读到随附的配置文件。'));
children.push(h2('5.3　数据库初始化与升级'));
children.push(p('生产环境执行初始化脚本建库后，按编号顺序应用升级脚本（均为幂等）；连接串口令通过环境变量或本地机密文件注入，不以明文写入配置文件。各 Agent 仅需配置中心地址与 Token。'));

const doc=new Document({styles:{default:{document:{run:{font:'Microsoft YaHei',size:21}}},paragraphStyles:[{id:'Heading1',name:'Heading 1',basedOn:'Normal',next:'Normal',quickFormat:true,run:{size:30,bold:true,color:'1F4E79',font:'Microsoft YaHei'},paragraph:{spacing:{before:300,after:160},outlineLevel:0}},{id:'Heading2',name:'Heading 2',basedOn:'Normal',next:'Normal',quickFormat:true,run:{size:25,bold:true,color:'2E5C8A',font:'Microsoft YaHei'},paragraph:{spacing:{before:220,after:120},outlineLevel:1}},{id:'Heading3',name:'Heading 3',basedOn:'Normal',next:'Normal',quickFormat:true,run:{size:22,bold:true,color:'303133',font:'Microsoft YaHei'},paragraph:{spacing:{before:160,after:90},outlineLevel:2}}]},numbering:{config:[{reference:'b',levels:[{level:0,format:LevelFormat.BULLET,text:'•',alignment:AlignmentType.LEFT,style:{paragraph:{indent:{left:600,hanging:280}}}}]},{reference:'s',levels:[{level:0,format:LevelFormat.DECIMAL,text:'%1.',alignment:AlignmentType.LEFT,style:{paragraph:{indent:{left:600,hanging:320}}}}]}]},sections:[{properties:{page:{size:{width:12240,height:15840},margin:{top:1440,right:1440,bottom:1440,left:1440}}},footers:{default:new Footer({children:[new Paragraph({alignment:AlignmentType.CENTER,children:[new TextRun({text:'SharePoint 监测预警与归档系统 · 产品功能与部署说明　　第 ',size:16,color:'909399'}),new TextRun({children:[PageNumber.CURRENT],size:16,color:'909399'}),new TextRun({text:' 页',size:16,color:'909399'})]})]})},children}]});
Packer.toBuffer(doc).then(buf=>{fs.writeFileSync(OUT,buf);console.log('OK -> '+OUT+'  '+(buf.length/1024).toFixed(0)+' KB  figs='+figNo);}).catch(e=>{console.error('ERR',e.message);process.exit(1);});
