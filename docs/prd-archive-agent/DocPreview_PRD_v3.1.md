**DocPreview**

**独立文档预览与编辑服务**

**可落地 PRD 与 SharePoint IIS 部署方案**

| **版本**         | v3.1                                                       |
|------------------|------------------------------------------------------------|
| **日期**         | 2026-09-20                                                 |
| **部署形态**     | ASP.NET Core + Browser Viewer + 私有 LibreOffice Runtime   |
| **核心原则**     | 业务系统提供 readUrl / writeUrl；DocPreview 不持有正式文件 |
| **建议生产形态** | 独立 IIS AppPool；可作为 SharePoint IIS 子应用部署         |

| **一句话定位** DocPreview 是企业内部通用 Document Gateway：业务系统只需提供文件读取/写回接口，即可获得统一的在线预览、老格式转换、损坏修复、基础编辑与审计能力。 |
|------------------------------------------------------------------------------------------------------------------------------------------------------------------|

# **0. 执行摘要**

本方案将文档预览能力从 SharePoint、DMS、归档中心等业务系统中解耦，形成独立 DocPreview 服务。业务系统负责权限与正式文件，DocPreview 负责安全取流、格式判定、浏览器渲染、必要的老格式转换/修复、编辑写回和审计。

| **主题**        | **最终决定**                                                                                                |
|-----------------|-------------------------------------------------------------------------------------------------------------|
| 后端            | C# / ASP.NET Core；部署为独立 IIS Application 或 Kestrel 服务                                               |
| 现代格式        | DOCX / XLSX / PPTX / PDF / 图片 / 文本优先浏览器直接预览                                                    |
| 老格式          | DOC / XLS / PPT 由随应用携带的私有 LibreOffice Runtime 转为 OOXML                                           |
| LibreOffice     | 不在 Windows 中安装，不注册服务/COM；仅作为 DocPreview 私有 Runtime 按需启动                                |
| 转换并发        | 默认最多 2 个 Worker；独立 Profile、独立 Temp、120 秒超时、强杀进程树                                       |
| 缓存            | 按源文件 SHA256 缓存转换结果；同一文件并发请求合并为一个 Conversion Job                                     |
| 业务权限        | 由业务系统判断；DocPreview 不建立自己的用户/权限体系                                                        |
| 内容留存        | 不保留业务正式文件；只保留临时文件、转换缓存和审计元数据                                                    |
| SharePoint 部署 | 可以放在 SharePoint 自己的 IIS Site 下作为子应用，但必须独立 AppPool 和物理目录；生产上独立 Site 隔离性更好 |

# **1. 产品目标与边界**

## **1.1 建设目标**

- 为 SharePoint、DMS、归档系统及其它业务系统提供统一的文档在线预览入口。

- 减少各业务系统重复开发 Word / Excel / PowerPoint / PDF 预览能力。

- 现代格式尽量在浏览器侧渲染，降低服务端 CPU、内存与并发压力。

- 老 Office 格式在服务端按需转换为对应 OOXML 新格式，再进入同一套 Viewer。

- 异常文件可检测、可降级、可修复则修复，但绝不覆盖原件。

- 支持基础单用户编辑和直接写回，由业务系统负责权限、冲突和版本逻辑。

## **1.2 明确不做**

- 不做 Microsoft Office COM Automation。

- 不做服务端完整 Office UI，也不把所有 Office 文件统一转 PDF。

- P0 不做多人实时协同、批注、Track Changes、版本管理和审批流。

- 不建立独立用户体系，不接管业务系统授权判断。

- 不长期保存业务文件，不直接访问 SharePoint Content DB。

- 不引入 Redis、RabbitMQ、SQL Server 或 Docker 作为必需依赖。

# **2. 总体架构**

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>用户<br />
↓<br />
业务系统页面<br />
↓<br />
业务系统后端（权限判断）<br />
↓ POST /api/sessions<br />
DocPreview<br />
↓ 返回临时 viewerUrl<br />
业务系统 iframe / 新窗口打开<br />
↓<br />
DocPreview Viewer<br />
↓ GET /api/sessions/{token}/content<br />
DocPreview 使用 readUrl 安全取文件<br />
↓<br />
文件判定<br />
├─ DOCX/XLSX/PPTX/PDF/图片/文本 → 浏览器直接预览<br />
└─ DOC/XLS/PPT → SHA256 Cache → Conversion Worker → OOXML → 浏览器预览</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

| **关键设计** 业务系统掌握权限、正式文件和真实访问凭证；浏览器只获得短期 Session Token，不获得业务系统的 Authorization Token。 |
|-------------------------------------------------------------------------------------------------------------------------------|

# **3. 业务系统如何触发预览 - 完整流程**

| **步骤**                     | **处理说明**                                                                          |
|------------------------------|---------------------------------------------------------------------------------------|
| 1\. 用户点击“预览”           | 业务系统页面上的预览按钮触发业务系统自己的后端接口，而不是浏览器直接调用 DocPreview。 |
| 2\. 业务系统先做权限判断     | 根据当前用户和 DocumentId 判断是否允许查看；没有权限时由业务系统直接拒绝。            |
| 3\. 业务系统取得文件元数据   | 获取文件名、readUrl、当前用户，以及必要时用于读取文件的 Authorization Header。        |
| 4\. 业务系统后端创建 Session | 服务端调用 DocPreview 的 POST /api/sessions，并使用 X-Api-Key 标识调用方。            |
| 5\. DocPreview 校验          | 校验 API Key、AllowedHosts、user、mode、TTL 等；成功后在内存建立短期 Session。        |
| 6\. 返回 viewerUrl           | DocPreview 返回 token、viewerUrl、expiresAt；业务系统只把 viewerUrl 交给浏览器。      |
| 7\. 页面打开 Viewer          | 业务系统使用 iframe 或新窗口打开 /s/{token}。                                         |
| 8\. Viewer 请求文件内容      | 浏览器请求 /api/sessions/{token}/content；不直接访问业务系统 readUrl。                |
| 9\. DocPreview 服务器端取流  | DocPreview 从 Session 中取得 readUrl 与认证 Header，并在服务器端请求业务文件。        |
| 10\. 识别与健康检查          | 根据扩展名、Magic Number、结构和大小判断文件类型及健康状态。                          |
| 11\. 渲染或转换              | 现代格式直接浏览器预览；DOC/XLS/PPT 进入缓存、转换和结果体检流程。                    |
| 12\. 记录审计                | 记录谁、何时、查看/编辑哪个文件、结果和健康状态；不记录正文和敏感 Token。             |

## **3.1 Session 创建示例**

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>POST /docpreview/api/sessions<br />
X-Api-Key: &lt;project-key&gt;<br />
Content-Type: application/json<br />
<br />
{<br />
"name": "季度报告.docx",<br />
"readUrl": "http://archive/api/files/12345/content",<br />
"headers": { "Authorization": "Bearer ..." },<br />
"user": "CONTOSO\\svc-monitoring",<br />
"mode": "view",<br />
"ttlSeconds": 1800<br />
}</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>200 OK<br />
{<br />
"token": "8fd7ab92...",<br />
"viewerUrl": "/docpreview/s/8fd7ab92...",<br />
"editorUrl": null,<br />
"expiresAt": "2026-09-20T16:30:00+08:00"<br />
}</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

## **3.2 为什么必须经过 Session**

- 避免把业务系统 Authorization Token 写进浏览器 URL 或前端代码。

- 统一控制 TTL、查看/编辑模式和用户身份。

- 便于建立审计关联，并在过期后自动失效。

- 业务系统与 Viewer 解耦：Viewer 不需要理解 SharePoint、DMS 或归档系统的认证机制。

## **3.3 四方职责与调用边界**

| **参与方**   | **必须承担的职责**                                                                                       | **明确不做**                                                                |
|--------------|----------------------------------------------------------------------------------------------------------|-----------------------------------------------------------------------------|
| 业务系统前端 | 用户点击预览/编辑；调用业务系统自己的 Preview API；拿到 viewerUrl 后用 iframe 或新窗口打开               | 不直接持有 DocPreview API Key；不直接拿业务文件 Authorization 调 DocPreview |
| 业务系统后端 | 校验当前用户权限；根据 DocumentId 取得文件名、readUrl/writeUrl 和读取凭证；服务端创建 DocPreview Session | 不把业务 Authorization、API Key 暴露给浏览器                                |
| DocPreview   | 校验调用方、建立短期 Session、服务器端取流、文件判定、转换/修复、Viewer、写回转发和审计                  | 不重新判断业务权限；不成为正式文件库；不建立业务用户体系                    |
| 业务文件接口 | 按照 readUrl 提供文件流；编辑场景按照 writeUrl 接收新文件；可自行做版本/并发控制                         | 不需要了解 Viewer、LibreOffice 或前端渲染实现                               |

## **3.4 业务系统推荐接入方式**

业务页面的“预览”按钮应调用业务系统自己的后端接口，例如 POST /api/documents/{id}/preview。该接口完成权限判断并创建 DocPreview Session，最后只把 viewerUrl 返回给前端。

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>Browser<br />
↓ POST /api/documents/12345/preview<br />
Business Backend<br />
├─ 1. 检查当前用户是否能查看 DocumentId=12345<br />
├─ 2. 取得 name / readUrl / Authorization<br />
└─ 3. POST DocPreview /api/sessions<br />
↓<br />
返回 viewerUrl<br />
↓<br />
Business Backend → Browser<br />
↓<br />
iframe.src = viewerUrl</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

| **禁止方式** 浏览器不要直接 POST /api/sessions，也不要把 X-Api-Key、readUrl 所需 Authorization 或业务系统内部凭证放在 JavaScript 中。 |
|---------------------------------------------------------------------------------------------------------------------------------------|

## **3.5 Viewer 打开后的服务端取流过程**

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>Browser<br />
↓ GET /docpreview/s/{token}<br />
DocPreview 返回 Viewer 页面<br />
↓<br />
Browser<br />
↓ GET /docpreview/api/sessions/{token}/content<br />
DocPreview<br />
↓ 根据 token 找到内存 Session<br />
↓ 使用 readUrl + Session 中的业务认证 Header<br />
Business File API<br />
↓ 返回原始文件流<br />
DocPreview<br />
↓ 文件判定 / Range / 健康检查 / 必要时转换<br />
Browser Viewer<br />
↓ 渲染文档</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

浏览器从始至终只访问 DocPreview，不直接访问业务系统的真实 readUrl。这样可以把文件访问凭证隔离在服务端，并允许 DocPreview 统一做 Range、文件大小限制、健康检查、转换、审计和降级。

## **3.6 只读与编辑模式差异**

| **项目**     | **view 模式**                        | **edit 模式**                                             |
|--------------|--------------------------------------|-----------------------------------------------------------|
| Session 参数 | mode=view；writeUrl 可不传           | mode=edit；必须提供 writeUrl                              |
| 页面入口     | /s/{token}                           | /e/{token}                                                |
| 文件读取     | 通过同一 content GET 接口            | 通过同一 content GET 接口                                 |
| 保存         | 不提供保存能力                       | PUT /api/sessions/{token}/content                         |
| 并发控制     | 无                                   | DocPreview 透传 X-Base-Sha256，由业务系统决定是否拒绝覆盖 |
| 业务权限     | Session 创建前由业务系统检查查看权限 | Session 创建前由业务系统检查编辑权限                      |

# **4. 文件类型与处理策略**

| **类型**  | **处理方式**                                   | **是否经过 LibreOffice** |
|-----------|------------------------------------------------|--------------------------|
| DOCX      | 浏览器 Viewer 直接预览                         | 否                       |
| XLSX      | 浏览器 Viewer 直接预览；大表先做单元格数预探测 | 否                       |
| PPTX      | 浏览器 Viewer 直接预览                         | 否                       |
| PDF       | 浏览器 PDF Viewer                              | 否                       |
| 图片/文本 | 浏览器直接预览                                 | 否                       |
| DOC       | 转 DOCX 后进入同一 Viewer                      | 是                       |
| XLS       | 转 XLSX 后进入同一 Viewer                      | 是                       |
| PPT       | 转 PPTX 后进入同一 Viewer                      | 是                       |

| **原则** 不把 Office 统一转换成 PDF。老格式转换成对应的新 Office 格式，避免维护第二套 Office 浏览体验。 |
|---------------------------------------------------------------------------------------------------------|

# **5. 私有 LibreOffice Runtime 方案**

DocPreview 不要求在服务器通过 MSI 安装 LibreOffice。发布包携带一份私有 Runtime，DocPreview 仅在需要老格式转换或特定修复时启动 soffice。

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>C:\WebApps\DocPreview\<br />
├─ DocPreview.exe / DocPreview.dll<br />
├─ appsettings.json<br />
├─ wwwroot\<br />
├─ runtime\<br />
│ └─ libreoffice\<br />
│ └─ program\soffice.exe<br />
├─ cache\convert\<br />
├─ temp\<br />
└─ logs\audit\</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

- 不注册 Windows Service。

- 不注册 Office COM。

- 不需要用户安装客户端插件。

- Runtime 由 DocPreview 统一管理，普通用户不可直接调用。

# **6. 多用户与转换并发设计**

| **核心概念** 系统在线用户数不等于 LibreOffice 转换并发数。100 个用户同时预览现代格式时，可以产生 0 个 soffice 进程。 |
|----------------------------------------------------------------------------------------------------------------------|

## **6.1 固定转换 Worker**

P0 默认 MaxConcurrent = 2。第三个及之后的老格式转换请求进入队列。并发数后续只能根据真机压测从 2 调整到 3 或 4。

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>Conversion Queue<br />
↓<br />
┌───────────────┐<br />
│ Worker 1 │ → 独立 soffice + 独立 Profile<br />
├───────────────┤<br />
│ Worker 2 │ → 独立 soffice + 独立 Profile<br />
└───────────────┘<br />
↓<br />
OOXML Cache → Viewer</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

## **6.2 Profile 与目录隔离**

每个 Job 必须拥有独立 input、output 和 UserInstallation Profile，禁止并发转换共用同一个 LibreOffice Profile。

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>temp/{JobId}/<br />
├─ input/<br />
├─ output/<br />
└─ profile/</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>soffice.exe<br />
-env:UserInstallation=file:///.../temp/{JobId}/profile<br />
--headless --nologo --nodefault --norestore<br />
--convert-to docx<br />
--outdir .../output<br />
.../input/report.doc</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

## **6.3 一个文件一个进程**

第一阶段采用“一次转换 = 一个独立 LibreOffice 进程”。转换完成正常退出；异常或超时则杀掉整棵进程树。这样坏文件只影响当前 Job，不污染后续请求。

## **6.4 超时与强制回收**

| **配置**       | **默认值/行为**                        |
|----------------|----------------------------------------|
| TimeoutSeconds | 120 秒                                 |
| 超时动作       | Kill entire process tree               |
| 临时目录       | 无论成功/失败均清理                    |
| 异常结果       | conversion_timeout / conversion_failed |
| 主服务         | 单个转换异常不得导致 DocPreview 崩溃   |

# **7. SHA256 缓存与同文件任务合并**

老格式转换前计算源文件 SHA256。缓存 Key 使用 SHA256 + TargetFormat。相同内容再次打开时直接复用转换结果，不再次启动 LibreOffice。

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>A.doc<br />
↓ SHA256<br />
├─ Cache Hit → 直接返回 A.docx<br />
└─ Cache Miss → Conversion Job → A.docx → Cache</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

如果 20 个用户同时打开同一个旧 DOC，只允许创建 1 个 Conversion Job，其余请求等待同一个 Task 结果。建议使用 ConcurrentDictionary\<SHA256, Lazy\<Task\<ConversionResult\>\>\> 或等效 SingleFlight 机制。

# **8. 文件健康检查与修复**

| **级别**  | **检查内容**                                 | **主要问题**             |
|-----------|----------------------------------------------|--------------------------|
| C1 容器   | Magic Number、ZIP/OLE/PDF 基础结构、文件长度 | 空文件、截断、扩展名不符 |
| C2 OOXML  | 核心部件、XML、rels、ZIP 中央目录            | 缺件、非法 XML、关系损坏 |
| C3 老格式 | OLE/CFB 关键流                               | DOC/XLS/PPT 结构异常     |
| C4 产物   | 转换后重新执行 C1+C2，并验证非空             | “转换成功但输出空壳”     |

## **8.1 修复链**

| **阶段** | **处理**                         |
|----------|----------------------------------|
| R0       | 体检通过，直接渲染               |
| R1       | LibreOffice 重新另存为目标新格式 |
| R2       | 强制输入格式/过滤器重试          |
| R3       | OOXML / OLE 可读文本与内容抢救   |
| R4       | ZIP / PDF 截断类修复             |
| R5       | 放弃在线预览，提供原文件下载     |

| **铁律** 任何转换和修复都不得覆盖业务原文件。转换/修复产物只进入 DocPreview 的 temp/cache。 |
|---------------------------------------------------------------------------------------------|

# **9. 编辑与写回**

编辑模式由业务系统创建 mode=edit 的 Session，并提供 writeUrl。Viewer 保存时调用 DocPreview，再由 DocPreview 原样转发到业务系统。

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>Browser Editor<br />
↓ PUT /api/sessions/{token}/content<br />
DocPreview<br />
↓ writeUrl + X-Base-Sha256<br />
Business System</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

- DocPreview 不审批。

- DocPreview 不做版本管理。

- DocPreview 不自动解决多人并发冲突。

- X-Base-Sha256 供业务系统选择是否做乐观并发校验。

# **10. API 契约**

| **方法** | **路径**                      | **用途**                            | **必选** |
|----------|-------------------------------|-------------------------------------|----------|
| POST     | /api/sessions                 | 业务系统服务端创建预览/编辑 Session | 是       |
| GET      | /s/{token}                    | 打开 Viewer 页面                    | 是       |
| GET      | /api/sessions/{token}/content | Viewer 获取文件内容，支持 Range     | 是       |
| GET      | /e/{token}                    | 编辑页                              | 可选模块 |
| PUT      | /api/sessions/{token}/content | 编辑后的文件写回                    | 可选模块 |

# **11. 安全设计**

## **11.1 业务身份与权限**

- 业务系统创建 Session 前先判断用户是否具有文件访问权限。

- user 必填，用于审计；DocPreview 不提供登录页面和用户目录。

- 每个业务系统使用独立 X-Api-Key 标识调用方。

## **11.2 SSRF 防护**

readUrl / writeUrl 的 Host 必须在 AllowedHosts 白名单内，否则返回 403 host_not_allowed。

## **11.3 Token 与敏感信息**

- 业务 Authorization 只存在于内存 Session，不落盘。

- 不得将业务 Authorization、API Key、正文写入审计日志。

- 浏览器只持有短期随机 token。

# **12. 审计**

采用 JSON Lines 追加写入。只留痕，不留内容。

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>{<br />
"ts":"2026-09-20T15:41:02+08:00",<br />
"caller":"archive",<br />
"user":"CONTOSO\\svc-monitoring",<br />
"name":"季度报告.doc",<br />
"action":"view",<br />
"health":"converted",<br />
"result":"ok",<br />
"size":48213,<br />
"clientIp":"192.0.2.5"<br />
}</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

建议统一 Health 状态：ok / converted / repaired / salvaged / unreadable。

# **13. SharePoint IIS 子应用部署**

DocPreview 可以部署在 SharePoint 自己的 IIS Web Site 下作为子应用程序。例如 SharePoint 地址为 http://spdoc，则 DocPreview 可使用 http://spdoc/docpreview。

| **必须条件** 必须是 IIS Application，而不是普通 Virtual Directory；必须使用独立 Application Pool，不能和 SharePoint 共用 AppPool。 |
|------------------------------------------------------------------------------------------------------------------------------------|

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>IIS<br />
└─ SharePoint - 80<br />
├─ / → SharePoint AppPool<br />
└─ /docpreview → DocPreviewPool<br />
Physical Path: C:\WebApps\DocPreview</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

## **13.1 推荐 IIS 配置**

| **项目**         | **SharePoint**             | **DocPreview**                           |
|------------------|----------------------------|------------------------------------------|
| IIS Site         | SharePoint - 80            | 同一 Site 下 /docpreview 子应用          |
| Application Pool | SharePoint 原 AppPool      | 独立 DocPreviewPool                      |
| CLR              | SharePoint 原配置          | No Managed Code                          |
| 物理目录         | SharePoint 管理目录        | C:\WebApps\DocPreview                    |
| 配置             | SharePoint web.config      | 独立最小化 web.config                    |
| 运行身份         | SharePoint Service Account | 低权限独立账号或 ApplicationPoolIdentity |

## **13.2 不要放入 SharePoint 目录**

DocPreview 文件不得放入以下目录作为业务部署路径：

- SharePoint Web Application 的 VirtualDirectories 目录。

- 15/16 HIVE 的 TEMPLATE、\_layouts 等目录。

建议独立物理目录：C:\WebApps\DocPreview。

## **13.3 SharePoint 子应用的主要风险**

SharePoint Web Application 的 web.config 和 IIS 层级配置复杂，子应用可能受到父级配置继承影响。常见风险包括 Handler/Module 重复、Authentication 继承及 HTTP 500.19。

因此 DocPreview 必须使用独立 AppPool，子应用 web.config 保持最小，并在 UAT 中验证身份认证、Handler、Static Content、WebSocket（如后续需要）等配置是否被父级继承影响。

## **13.4 子应用与独立 IIS Site 对比**

| **方案**              | **示例 URL**            | **隔离性** | **适用场景**                                                      |
|-----------------------|-------------------------|------------|-------------------------------------------------------------------|
| SharePoint IIS 子应用 | http://spdoc/docpreview | 较好       | 希望同域名/同端口，部署节点少                                     |
| 独立 IIS Site         | http://spdocpreview     | 最好       | 生产稳定性优先，避免 SharePoint web.config 继承和 CU/配置向导干扰 |

| **建议** 如果业务明确要求使用 http://spdoc/docpreview，可以采用子应用；如果 URL 没有硬性要求，生产环境更推荐同机独立 IIS Site + 独立 AppPool。 |
|------------------------------------------------------------------------------------------------------------------------------------------------|

## **13.5 ASP.NET Core IIS 托管依赖**

如果 DocPreview 作为 ASP.NET Core 应用直接托管在 IIS 子应用中，服务器需要具备 ASP.NET Core Hosting Bundle / AspNetCoreModuleV2。该依赖与 LibreOffice Runtime 是两回事：LibreOffice 不安装；Hosting Bundle 是 IIS 启动 ASP.NET Core 所需的一次性服务器组件。

| **组件**                    | **是否需要安装**        | **说明**                                                      |
|-----------------------------|-------------------------|---------------------------------------------------------------|
| Microsoft Office            | 否                      | DocPreview 不依赖 Office COM/Interop                          |
| LibreOffice MSI             | 否                      | 使用 DocPreview 私有 runtime\libreoffice 目录                 |
| ASP.NET Core Hosting Bundle | IIS 直接托管时需要      | 提供 AspNetCoreModuleV2；服务器已有对应版本时无需重复安装     |
| ARR + URL Rewrite           | 普通 IIS 托管不额外要求 | 只有采用独立 Kestrel + IIS 反向代理等特殊拓扑时按实际方案配置 |

## **13.6 AppPool、进程与文件权限隔离**

SharePoint 与 DocPreview 必须是两个独立 AppPool。DocPreviewPool 只获得自身目录所需权限，不授予 SharePoint Farm Account、Content DB 权限或本地管理员权限。

<table>
<colgroup>
<col style="width: 50%" />
<col style="width: 50%" />
</colgroup>
<thead>
<tr class="header">
<th><strong>目录/资源</strong></th>
<th><strong>DocPreviewPool 权限</strong></th>
</tr>
</thead>
<tbody>
<tr class="odd">
<td>C:\WebApps\DocPreview\wwwroot</td>
<td>Read</td>
</tr>
<tr class="even">
<td>C:\WebApps\DocPreview<br />
untime</td>
<td>Read / Execute</td>
</tr>
<tr class="odd">
<td>C:\WebApps\DocPreview\cache</td>
<td>Modify</td>
</tr>
<tr class="even">
<td>C:\WebApps\DocPreview emp</td>
<td>Modify</td>
</tr>
<tr class="odd">
<td>C:\WebApps\DocPreview\logs</td>
<td>Modify</td>
</tr>
<tr class="even">
<td>SharePoint Content DB</td>
<td>无直接访问权限</td>
</tr>
<tr class="odd">
<td>SharePoint 物理目录</td>
<td>默认无写权限</td>
</tr>
</tbody>
</table>

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>w3wp.exe (SharePoint AppPool)<br />
└─ SharePoint<br />
<br />
w3wp.exe / dotnet (DocPreviewPool)<br />
└─ DocPreview<br />
└─ ConversionManager<br />
└─ soffice.exe / soffice.bin</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

| **稳定性要求** LibreOffice 转换进程必须属于 DocPreview 的运行边界。转换卡死、超时或崩溃时，只允许影响当前 Conversion Job，不允许回收或占用 SharePoint AppPool。 |
|-----------------------------------------------------------------------------------------------------------------------------------------------------------------|

## **13.7 URL、路径与子应用 Base Path**

部署为 SharePoint 子应用后，DocPreview 的所有页面和 API 都必须正确识别 /docpreview Base Path。前端静态资源、Viewer API、Editor API 不能硬编码为站点根路径 /。

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>SharePoint: http://spdoc/<br />
DocPreview: http://spdoc/docpreview/<br />
<br />
POST /docpreview/api/sessions<br />
GET /docpreview/s/{token}<br />
GET /docpreview/api/sessions/{token}/content<br />
GET /docpreview/e/{token}<br />
PUT /docpreview/api/sessions/{token}/content</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

业务系统创建 Session 时返回的 viewerUrl/editorUrl 必须包含正确的 /docpreview 前缀；Viewer 内部请求 content API 时也必须基于应用 PathBase 生成地址。

## **13.8 SharePoint 生产变更与回归要求**

- 部署、升级或修改 DocPreview 时，不修改 SharePoint Web Application 自身 web.config 的业务逻辑配置；DocPreview 使用自己的 web.config。

- SharePoint CU、PSConfig 或 Web Application 配置变更后，需要回归验证 /docpreview 子应用是否仍可正常启动，重点检查父级 IIS 配置继承。

- 上线前必须回归 SharePoint 登录、列表/文档库、上传下载、Office Web Apps/WAC 预览及原有自定义模块，确认新增子应用没有影响 SharePoint 本体。

- 如果发现父级 web.config/Handler/Module 继承无法稳定隔离，应将 DocPreview 切换到同机独立 IIS Site，而不是继续修改 SharePoint 配置来适配 DocPreview。

# **14. SharePoint 子应用部署步骤**

1.  将完整发布目录复制到 C:\WebApps\DocPreview；不要放入 SharePoint VirtualDirectories、16 HIVE、\_layouts 等 SharePoint 管理目录。

2.  确认服务器已有目标 ASP.NET Core 版本所需 Hosting Bundle / AspNetCoreModuleV2；未安装时先按变更流程安装一次。LibreOffice 不执行 MSI 安装。

3.  创建独立 DocPreviewPool：No Managed Code；与 SharePoint AppPool 分离；使用 ApplicationPoolIdentity 或指定低权限服务账号。

4.  为 DocPreviewPool 配置最小 NTFS 权限：wwwroot/runtime Read，cache/temp/logs Modify；不给 Content DB 和 SharePoint 目录写权限。

5.  在 SharePoint 对应 IIS Site 上 Add Application，Alias=docpreview，Physical Path=C:\WebApps\DocPreview，Application Pool=DocPreviewPool。

6.  检查 DocPreview 自身 web.config，并验证父级 SharePoint web.config 没有导致 Handler、Module、Authentication 或配置节冲突。

7.  验证应用 PathBase：/docpreview 下的静态资源、/api/sessions、/s/{token}、/e/{token}、content GET/PUT 均可正确访问。

8.  验证 /docpreview/health 或等效健康检查；确认 cache/temp/logs 可写，runtime/libreoffice 可执行。

9.  从真实业务系统完成一次端到端预览：业务后端创建 Session → iframe 打开 viewerUrl → DocPreview 使用 readUrl 取流 → Viewer 渲染。

10. 测试 DOC/XLS/PPT 转换并确认 MaxConcurrent、独立 Profile、Timeout、Kill Process Tree、Cache 与 SingleFlight 正常。

11. 测试 edit Session 和 writeUrl 写回，确认业务系统自身权限、版本/并发策略仍由业务系统负责。

12. 执行 SharePoint UAT 回归，确认登录、页面、列表/文档库、上传下载、Office Web Apps/WAC 和现有自定义功能不受影响。

13. 记录回滚方式：删除或停用 /docpreview IIS Application 不应影响 SharePoint Web Application 本体。

# **15. 配置建议**

<table>
<colgroup>
<col style="width: 100%" />
</colgroup>
<thead>
<tr class="header">
<th>{<br />
"Preview": {<br />
"ApiKeys": { "&lt;key&gt;": "archive" },<br />
"AllowedHosts": [ "archive.corp.local", "192.0.2.3" ],<br />
"MaxBytes": 314572800,<br />
"MaxConcurrentStreams": 32,<br />
"SessionTtlSeconds": 1800,<br />
"MaxSessionTtlSeconds": 28800,<br />
"EditEnabled": true,<br />
"AuditPath": "logs/audit"<br />
},<br />
"Conversion": {<br />
"Enabled": true,<br />
"SofficePath": "runtime/libreoffice/program/soffice.exe",<br />
"CacheRoot": "cache/convert",<br />
"TempRoot": "temp",<br />
"MaxConcurrent": 2,<br />
"TimeoutSeconds": 120,<br />
"SingleFlight": true<br />
},<br />
"Repair": {<br />
"Enabled": true,<br />
"SalvageMaxBytes": 16777216<br />
}<br />
}</th>
</tr>
</thead>
<tbody>
</tbody>
</table>

# **16. 服务启动自检与降级**

启动时检查配置、目录权限、cache/temp/logs、LibreOffice Runtime 路径和轻量转换能力。

如果 soffice 不可用，DocPreview 本身仍应正常启动：DOCX/XLSX/PPTX/PDF 等现代格式继续可预览；DOC/XLS/PPT 自动降级为下载，并在页面提示“旧格式转换功能暂不可用”。

# **17. 性能与稳定性验收**

| **测试**                         | **验收要求**                                               |
|----------------------------------|------------------------------------------------------------|
| 现代格式并发                     | 多个 DOCX/XLSX/PPTX/PDF 并发查看不得启动 soffice           |
| 20 个不同老格式并发请求          | 同时运行的 Conversion Job 不超过 MaxConcurrent=2，其余排队 |
| 20 个用户打开同一 DOC            | 实际只产生 1 次转换                                        |
| 连续 100 DOC / 100 XLS / 100 PPT | 主服务不崩溃，无结果串文件                                 |
| 损坏文件/异常扩展名              | 单个坏文件不能影响后续 Worker                              |
| 转换超时                         | 整棵 soffice 进程树被清理                                  |
| 压测结束                         | 无异常残留 soffice.exe / soffice.bin                       |
| 原件保护                         | 任何转换/修复不得修改业务原文件                            |

# **18. P0 开发拆分**

| **阶段**               | **范围**                                                                                  |
|------------------------|-------------------------------------------------------------------------------------------|
| P0-1 服务骨架          | ASP.NET Core、Session、API Key、AllowedHosts、Range Proxy、Viewer Route、Audit            |
| P0-2 Viewer            | DOCX/XLSX/PPTX/PDF/Image/Text                                                             |
| P0-3 ConversionManager | 私有 LibreOffice Runtime、SemaphoreSlim(2)、独立 Profile/Temp、Timeout、Kill Process Tree |
| P0-4 Conversion Cache  | SHA256 Cache、SingleFlight、缓存清理                                                      |
| P0-5 体检与修复        | C1-C4、R0-R5                                                                              |
| P0-6 编辑写回          | Editor、PUT、writeUrl、X-Base-Sha256、Audit                                               |
| P0-7 生产验证          | 正常/大/损坏/旧格式、并发、长时间运行、进程泄漏、异常恢复                                 |

# **19. 最终验收标准**

- 目标服务器无需安装 Microsoft Office。

- 目标服务器无需通过安装程序安装 LibreOffice；Runtime 随 DocPreview 私有发布目录提供。

- DOCX/XLSX/PPTX/PDF/图片/文本可以在线预览。

- DOC/XLS/PPT 可以按需自动转换后预览。

- 转换并发始终受 MaxConcurrent 控制。

- 每个转换任务使用独立 Profile、Temp 和 Output。

- 转换超时或崩溃后能完整清理进程树，主服务继续工作。

- 同一内容不得重复并发转换。

- 浏览器不得获得业务系统 Authorization Token。

- 任何预览、转换、修复不得覆盖业务原文件。

- 审计可追溯谁、何时、对哪个文件执行了什么操作以及结果，但不保存正文。

- 如果部署为 SharePoint IIS 子应用，必须独立 AppPool、独立物理目录，并通过 SharePoint 回归测试。

# **20. 最终建议**

| **产品层面** 保持 DocPreview 的职责单一：Document Gateway，而不是再造 Office Server。现代格式优先浏览器渲染，老格式才调用服务端转换。 |
|---------------------------------------------------------------------------------------------------------------------------------------|

| **稳定性层面** LibreOffice Runtime 可以作为免费转换引擎使用，但必须由 ConversionManager 严格治理：并发闸门、Profile 隔离、Job 隔离、超时强杀、缓存和 SingleFlight 缺一不可。 |
|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|

| **SharePoint 部署层面** 需要同域名时可用 /docpreview 子应用；生产隔离性优先时使用独立 IIS Site。无论哪种方式，都必须与 SharePoint AppPool 隔离。 |
|--------------------------------------------------------------------------------------------------------------------------------------------------|

# **附录 A. 关键路径速查**

| **对象**            | **路径/地址示例**                            |
|---------------------|----------------------------------------------|
| 业务创建 Session    | POST /docpreview/api/sessions                |
| Viewer              | GET /docpreview/s/{token}                    |
| 文件内容            | GET /docpreview/api/sessions/{token}/content |
| Editor              | GET /docpreview/e/{token}                    |
| 写回                | PUT /docpreview/api/sessions/{token}/content |
| 应用目录            | C:\WebApps\DocPreview                        |
| LibreOffice Runtime | runtime\libreoffice\program\soffice.exe      |
| 转换缓存            | cache\convert                                |
| 临时目录            | temp\\JobId}                                 |
| 审计日志            | logs\audit                                   |

# **附录 B. 关键错误码建议**

| **错误码**            | **含义**                         |
|-----------------------|----------------------------------|
| missing_user          | 创建 Session 时未传 user         |
| invalid_api_key       | 调用方 API Key 无效              |
| session_not_found     | Session 不存在                   |
| session_expired       | Session 已过期                   |
| host_not_allowed      | readUrl/writeUrl Host 不在白名单 |
| file_too_large        | 超过在线处理上限                 |
| file_unreadable       | 文件结构不可读                   |
| conversion_queue_full | 转换队列达到保护上限             |
| conversion_timeout    | LibreOffice 转换超时             |
| conversion_failed     | 转换失败                         |
| repair_failed         | 修复失败                         |
| write_url_missing     | 编辑 Session 未配置 writeUrl     |
| write_failed          | 业务系统写回失败                 |
