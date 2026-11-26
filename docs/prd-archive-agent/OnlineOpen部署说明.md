# 只读在线打开模块（Archive.OnlineOpen）部署说明

适用：PRD v3 R8（占位保原名 + 只读在线打开：SP 页面 / Office / WebDAV）。

## 1. 组成

| 部件 | 说明 |
|---|---|
| `Archive.Core.dll` | 决策逻辑（`OnlineOpenModule` + `ArchiveOpenRouter` + `ArchivePlaceholderPlan`），已单测覆盖 |
| `Archive.OnlineOpen.dll` | WFE 上的 HttpModule 适配层（System.Web；net472） |
| 中心接口 | `GET /api/archive/online-open/resolve`、`GET /api/archive/open/{id}/{name}`、`POST /api/archive/agent/online-open/denied`、`GET /api/archive/open-audit` |

## 2. 安装（每台 WFE）

1. 把 `Archive.Core.dll`、`Archive.OnlineOpen.dll` 及其依赖（`System.Text.Json.dll` 等）放到 Web 应用的 `bin` 目录（或 GAC）；
2. 在每个 Web 应用的 `web.config` 注册模块与配置：

```xml
<configuration>
  <appSettings>
    <add key="ArchiveOnlineOpen:CenterBaseUrl" value="http://192.0.2.3:5000" />
    <!-- 本模块接管的站点路径；"/" 表示整个 Web 应用；多个用逗号分隔 -->
    <add key="ArchiveOnlineOpen:SitePaths" value="/sites/ArchTest01,/sites/A" />
    <!-- 中心不可达时：true=全部放行（旧行为，不推荐）；false=写动词 403、读动词放行（安全优先，默认） -->
    <add key="ArchiveOnlineOpen:FailOpen" value="false" />
    <add key="ArchiveOnlineOpen:CacheSeconds" value="30" />
    <add key="ArchiveOnlineOpen:TimeoutSeconds" value="5" />
    <!-- 若中心开启了 Agent Token 校验，可选配置 -->
    <add key="ArchiveOnlineOpen:AgentToken" value="" />
  </appSettings>
  <system.webServer>
    <modules>
      <!-- 不要加 preCondition="managedHandler"，且要放在 <modules> 最前 -->
      <add name="ArchiveOnlineOpen" type="Archive.OnlineOpen.ArchiveOnlineOpenModule, Archive.OnlineOpen" />
    </modules>
  </system.webServer>
</configuration>
```

3. `iisreset` 或回收应用池；
4. **前置条件（必须）**：该 Web 应用（区域）必须**启用 Windows 认证并关闭匿名**——归档只读打开要求
   Windows/AD 身份，匿名请求模块拿不到用户（中心按设计 401）。关闭匿名（可回滚）：

```powershell
.\tools\Set-SiteWindowsAuth.ps1 -Action show              # 看现状
.\tools\Set-SiteWindowsAuth.ps1 -Action disableAnonymous  # appcmd 提交到 apphost + 回收应用池
.\tools\Set-SiteWindowsAuth.ps1 -Action enableAnonymous    # 需要还原时
```

> 现场实测（2026-09-19）：该 Web 应用原本"匿名 + Windows"都开 → IIS 选择匿名、不质询 →
> 模块拿不到身份 → 归档读取一律 401、WebDAV 映射读不到内容（写仍被 FailOpen=false 拦住）。
> 关闭匿名后：协议层 GET 200/1044 字节真实内容、写动词全 403，WebDAV 映射读到真实内容且覆盖/删除被拒。

## 3. 行为矩阵（已单测覆盖，见 `OnlineOpenModuleTests`）

| 请求 | 已归档 | 未归档 |
|---|---|---|
| `GET` / `HEAD` | 由归档存储返回真实内容：`inline`、`Accept-Ranges: bytes`、`X-Archive-ReadOnly: 1`、支持 Range 与 HEAD | 放行（SharePoint 原管道） |
| `OPTIONS` | `200` + `DAV: 1,2` + `Allow: GET, HEAD, OPTIONS, PROPFIND`，**不声明 LOCK**（Office 因此以只读打开） | 放行 |
| `PROPFIND` | `207` 只读属性（含归档长度；`supportedlock` 为空 = 不支持锁） | 放行 |
| `PUT/POST/DELETE/MOVE/COPY/PROPPATCH/MKCOL/LOCK/UNLOCK/PATCH` | `403` + `X-Archive-ReadOnly: 1`，并上报中心写拒绝审计 | 放行 |
| 未知方法 | `403`（保守拒绝） | 放行 |
| 中心不可达 | 默认**写动词 403、读动词放行**（`FailOpen=false`，安全优先）；`FailOpen=true` 才全部放行 | 放行 |

### 3.1 三个现场坑（2026-09-19，均已修复）

1. **拦截阶段不能用 BeginRequest**：此时 ASP.NET 认证还没跑，`HttpContext.User` 与
   `HttpRequest.LogonUserIdentity` **都为空** → 转发给中心的请求不带身份 → 一律 401。
   已改为 `PostAuthenticateRequest`（仍早于处理器执行，能拦写）。
2. **`HttpContext.Current` 在 `ConfigureAwait(false)` 之后会丢**：只读代理在 await 之后写响应时抛
   `NullReferenceException`，被"模块异常不阻断 SharePoint"的兜底吞掉 → **放行** →
   WebDAV/浏览器读到的是占位内容（现象：能读到 469 字节占位、写却被拒）。已用 `AsyncLocal<HttpContext>`
   捕获请求上下文，并在日志里记录异常类型与栈顶。
3. **自检日志不可写就没法排查**：`PostAuthenticateRequest` 阶段线程可能是被模拟的登录用户，
   `C:\ProgramData\ArchiveOnlineOpen` 的 ACL 太紧会静默写不进去。部署脚本已 `icacls` 授权 Users:Modify。

另外：WebClient（WebDAV 重定向器）**有内容缓存**，改完模块后要 `Restart-Service WebClient` 再验证；
映射 URL 用客户端能解析的主机名（现场主机名解析不到，改用 IP）。

## 4. 验收步骤（对应 PRD 的 V1–V4）

| 编号 | 验证 | 通过标准 |
|---|---|---|
| V1 | SP 页面用 Office Web App 打开归档文档 | 能只读渲染真实内容（若 OOS 无法经 `wopi.ashx` 取代理内容，则按降级链走只读下载/水合） |
| V2 | WebDAV 客户端（资源管理器映射/Office 直接打开） | **现场已验证**：`net use` 映射成功，读取得到**真实归档内容**（1044 字节，SHA256 与归档一致），
覆盖/删除被拒（SOM 实况校验未被改动）——见 `tools/Drill-WebDavOpen.ps1`（3 轮通过） |
| V3 | Office 只读行为 | 打开后标题栏显示只读；不产生锁与回写 |
| V4 | 存储读取压力 | 代理读取归档存储时无异常延迟；必要时开启边缘缓存 |

协议层矩阵（`tools/Verify-OnlineOpen.ps1 -Rounds 3`，现场 3 轮一致）：

```
GET  200 len=1044 readOnly=1 disposition=inline
HEAD 200 len=1044
PUT/LOCK/UNLOCK/PROPPATCH/DELETE/MOVE 403 readOnly=1
OPTIONS 200 DAV=1,2 Allow=GET, HEAD, OPTIONS, PROPFIND（不含 LOCK）
PROPFIND 207
打开审计：GET/Allowed（带登录用户），写拒绝：DeniedWrite
```

配套检查：

### 4.1 降级链（OOS 不可用时）

V1 不通过（无 OOS）时按 PRD 自动降级，两条路径都已真机验证：

1. **只读下载**：`/api/archive/open/{id}/{name}`（inline + Range + HEAD，中心侧 200/1044 字节 + `X-Archive-ReadOnly`）；
2. **按需水合**：`POST /api/archive/online-open/recall`（或还原接口）→ 创建 Restore 任务 → SOM 版 Agent 把真实内容**原地覆盖**占位：

```powershell
.\tools\Drill-RecallHydration.ps1        # 启动 SOM Agent → recall → 轮询状态 → SOM 校验原位置内容
```

> 注意：水合**默认按 `Overwrite`** 回原位置（早期版本未下发冲突模式，Agent 默认 Rename，会把内容写成
> `xxx.restored-<时间>.bin` 而原地仍是占位——用户会以为没还原）。若确实要改名保留，请显式传 `conflictMode`。

```powershell
# 1) 解析是否命中归档
Invoke-RestMethod "http://192.0.2.3:5000/api/archive/online-open/resolve?siteUrl=http://win-0hcos5to4j1/sites/ArchTest01&url=/sites/ArchTest01/Shared%20Documents/arch-big-ArchTest01.bin"
# 2) 只读打开（应 200 + inline + X-Archive-ReadOnly）
curl.exe -I "http://192.0.2.3:5000/api/archive/open/<archiveId>/<fileName>"
# 3) 写入应被拒（403），并在打开审计中留痕
curl.exe -X PUT "http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents/arch-big-ArchTest01.bin" --data "x"
Invoke-RestMethod "http://192.0.2.3:5000/api/archive/open-audit?archiveId=<archiveId>"
```

## 5. 已知限制

1. **目录列表里的长度**：占位文件本身很小，WebDAV `PROPFIND` 的属性由本模块改写为**归档真实长度**；但 SharePoint 原生资源管理器视图可能仍按占位长度显示（v2 计划重写原生 PROPFIND 响应）；
2. **OOS/WOPI 兼容性**需现场验证（V1）：OOS 通过 `/_vti_bin/wopi.ashx` 取文件，本模块已覆盖该路径的 GET/HEAD；若不兼容则按降级链（读只读下载/按需水合）；
3. 模块位于 SharePoint 管道最前，建议先在单台 WFE 灰度（同 PRD 的金丝雀流程）。

## 6. 现场部署实录（2026-09-19，192.0.2.3 / Web 应用 `SharePoint - 80`）

已用 `tools/Deploy-OnlineOpen.ps1` + `tools/Verify-OnlineOpen.ps1` 完成一次真实部署与验证，**踩到的 4 个坑与修法**（都在脚本里固化了）：

| # | 现象 | 根因 | 修法 |
|---|---|---|---|
| 1 | 模块完全不执行（PUT 200、OPTIONS 返回 SharePoint 自己的 Allow） | 注册时带 `preCondition="managedHandler"`——SharePoint 文档下载走**非托管**处理器 | 去掉 preCondition |
| 2 | 仍不执行 | 模块被 `AppendChild` 到 `<modules>` **末尾**，排在 SPRequestModule 之后；请求在到达本模块前已被 SP 管道处理 | 注册到 `<modules>` **最前**（`InsertBefore` 第一个非 clear 元素） |
| 3 | 模块执行了但 `handled=False`（解析调用失败 → 默认放行） | `System.Runtime.CompilerServices.Unsafe 4.0.4.1` 绑定失败（SharePoint 已加载不同版本） | 注入 9 条 assemblyBinding 重定向；**注意子元素必须创建在 `urn:schemas-microsoft-com:asm.v1` 命名空间下**，无命名空间会被 CLR 忽略 |
| 4 | 同上 | 模块 HttpClient 走系统代理，内部调用中心失败 | `HttpClientHandler.UseProxy = false` |

验证结果（连续 3 轮完全一致）：

| 请求 | 结果 |
|---|---|
| `PUT` 归档文档 | **403** + `X-Archive-ReadOnly: 1`（未部署前为 200，会真实改写文件） |
| `OPTIONS` | 200，`Allow: GET, HEAD, OPTIONS, PROPFIND`，**不含 LOCK**（Office 因此只读打开） |
| `PROPFIND` | 207 只读属性（`supportedlock` 为空） |
| `GET`（匿名） | 401 + `X-Archive-ReadOnly: 1`，中心审计记录 `DeniedAnonymous`（归档内容必须带 Windows 身份） |
| GET（带身份，中心直连） | 200 + `inline` + `X-Archive-ReadOnly: 1` + `Accept-Ranges: bytes` + 归档真实内容 + 审计 `Allowed` |

说明：本农场测试站点的文档路径允许**匿名读取**，因此 WFE 侧匿名 GET 归档文档按设计返回 401（要求身份）；带 Windows 身份的读取路径已由中心 `/api/archive/open` 现场验证通过。

### 6.1 WebDAV 方法矩阵实测（2026-09-19，连续 3 轮一致）

在服务器侧对归档文档执行完整 WebDAV 方法集：

| 方法 | 结果 |
|---|---|
| `OPTIONS` | 200，`Allow: GET, HEAD, OPTIONS, PROPFIND`，**不含 LOCK** |
| `PROPFIND` | 207（只读属性） |
| `PUT` / `LOCK` / `UNLOCK` / `PROPPATCH` / `DELETE` / `MOVE` | **403** + `X-Archive-ReadOnly: 1` |
| `GET` / `HEAD`（匿名） | 401 + `X-Archive-ReadOnly: 1`，中心审计记 `DeniedAnonymous` |

**环境限制**：本农场 Windows Server **未安装 WebDAV 重定向器（WebClient 服务）**，因此"资源管理器映射网络驱动器"的图形化验证无法在该服务器上完成（`net use` 报服务不存在）。WebDAV 协议层（上述方法矩阵）已验证通过。

### 6.2 降级链（按需水合）

当只读代理不可用（如存储异常/A 类方案未部署）时：

```
POST /api/archive/online-open/recall  { "archiveId": "ARC-...", "conflictMode": "Rename" }
→ { "recalled": true, "jobId": 123, "status": "RestoreRequested" }
```

- 幂等：已有未完成还原任务时返回 `alreadyRequested=true` 与同一 jobId；
- 非 `Archived` 状态返回 `recalled=false` + 当前状态；
- 匿名请求 401（并写打开审计）；
- 第三种降级：`GET /api/archive/open/{id}/{name}` 只读下载（inline + Range）。

### 6.3 OOS（SP 页面在线打开）探测结果 —— 本环境未部署

| 探测 | 结果 | 结论 |
|---|---|---|
| `GET http://win-0hcos5to4j1/_vti_bin/wopi.ashx` | **404** | SP 侧 WOPI 处理器未安装（未配置 OOS 集成） |
| `GET http://192.0.2.3/hosting/discovery` | 401（非 OOS 的匿名 XML） | 不是 OOS 发现端点 |
| `C:\ProgramData\Microsoft\OfficeWebApps`、`Program Files\Microsoft Office Web Apps`、`Program Files\Microsoft Office Online Server` | 均不存在 | 本机未安装 OOS |
| 配置库 `Objects` 中 OfficeWebApps/WOPI 实例 | 无 | 农场未注册 OOS 集成 |

因此 V1（SP 页面用 Office Web App 打开归档文档）**在本环境无法验证**——这是环境前置条件缺失，不是实现缺口。具备 OOS 后的验证步骤：

1. 在 OOS 上 `New-OfficeWebAppsFarm -InternalURL http://<oos> -AllowHttp`；在 SP 上 `New-SPOfficeWebAppsFarm`/`Set-SPOfficeWebAppsFarm` 建立信任；
2. `GET /_vti_bin/wopi.ashx` 应不再是 404；
3. 打开归档文档：若 WOPI 取文件走到只读代理（本模块已覆盖 `wopi.ashx` 的 GET/HEAD），OOS 应只读渲染；否则按 §6.2 降级链处理；
4. 用 `tools/Verify-OnlineOpen.ps1` 确认 `wopi.ashx` 路径同样返回只读内容且写方法被拒。
