using System;
using System.Collections.Generic;
using System.Configuration;

namespace Archive.OnlineOpen
{
    /// <summary>从 web.config appSettings 读取的模块配置。</summary>
    public sealed class OnlineOpenConfig
    {
        public string CenterBaseUrl { get; private set; } = "http://localhost:5000";
        public string[] SitePaths { get; private set; } = Array.Empty<string>();
        /// <summary>
        /// 中心不可达时是否"全部放行"。默认 **false = 安全优先**：写动词 403、读动词放行
        /// （现场实测：该值为 true 且模块指向的中心停服时，WebDAV 可直接覆盖归档文档）。
        /// </summary>
        public bool FailOpen { get; private set; } = false;
        public int CacheSeconds { get; private set; } = 30;
        public int TimeoutSeconds { get; private set; } = 5;
        public string? AgentToken { get; private set; }
        /// <summary>
        /// 我们自己的查看器页面地址（Discovery XML 里的 urlsrc），约定以 <c>?WOPISrc=</c> 结尾。
        /// </summary>
        public string WopiViewerUrlSrc { get; private set; } = "http://192.0.2.3:8080/?WOPISrc=";
        /// <summary>
        /// 显式"用我们的预览"标记：文件 URL 上带 <c>?spspreview=1</c>（库里的"归档预览"列就是这么填的）。
        /// 归档文件本来就会跳预览；未归档文件只有带这个标记才跳（保持"点文件名 = Office Online"不变）。
        /// </summary>
        public string PreviewMarker { get; private set; } = "spspreview";
        /// <summary>独立预览服务地址（未归档文件由 WFE 读出来后交给它渲染）。</summary>
        public string DocPreviewBaseUrl { get; private set; } = "http://192.0.2.3:8080";
        /// <summary>预览服务的调用方 Key（写审计用）。</summary>
        public string DocPreviewApiKey { get; private set; } = "";
        /// <summary>未归档文件的中转目录（WFE 本地，读出来先落盘，预览服务再拉走）。</summary>
        public string StageDir { get; private set; } = "C:\\ProgramData\\ArchiveOnlineOpen\\stage";
        /// <summary>中转文件有效期（秒）：预览服务取走后即可删除。</summary>
        public int StageTtlSeconds { get; private set; } = 900;
        /// <summary>后台清扫间隔（秒）。中转文件"发完即删"，这里只是兜底（异常/中断留下的残件）。</summary>
        public int StageSweepSeconds { get; private set; } = 300;
        /// <summary>中转目录总容量上限（MB）：超了就从最旧的开始删，避免把 WFE 磁盘撑爆。</summary>
        public int StageMaxMb { get; private set; } = 2048;
        /// <summary>
        /// 中转内容的取件口令：模块建会话时把它作为请求头交给预览服务，预览服务来拉流时会带回来。
        /// 只对持有该口令的调用方开放中介文件（令牌本身也是 32 字节随机）。
        /// </summary>
        public string StageKey { get; private set; } = "sps-stage-default";
        /// <summary>
        /// SP 对象模型解析用的主机名（形如 <c>http://win-0hcos5to4j1</c>）。
        /// 现场坑（2026-09-21 实测）：站点常用 IP 访问（http://192.0.2.3），但农场 AAM 里登记的是主机名，
        /// 于是 `new SPSite("http://192.0.2.3")` 直接报"找不到 Web 应用程序"。
        /// 未归档文件要用对象模型读，必须用**已登记的 AAM 地址**；留空则只用请求里的主机。
        /// </summary>
        public string? SomHost { get; private set; }

        public static OnlineOpenConfig Load()
        {
            var cfg = new OnlineOpenConfig();
            try
            {
                var s = ConfigurationManager.AppSettings;
                if (!string.IsNullOrWhiteSpace(s["ArchiveOnlineOpen:CenterBaseUrl"])) cfg.CenterBaseUrl = s["ArchiveOnlineOpen:CenterBaseUrl"]!.TrimEnd('/');
                var paths = s["ArchiveOnlineOpen:SitePaths"];
                if (!string.IsNullOrWhiteSpace(paths))
                {
                    var list = new List<string>();
                    foreach (var p in paths!.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)) list.Add(p.Trim());
                    cfg.SitePaths = list.ToArray();
                }
                if (bool.TryParse(s["ArchiveOnlineOpen:FailOpen"], out var fo)) cfg.FailOpen = fo;
                if (int.TryParse(s["ArchiveOnlineOpen:CacheSeconds"], out var cs)) cfg.CacheSeconds = cs;
                if (int.TryParse(s["ArchiveOnlineOpen:TimeoutSeconds"], out var ts)) cfg.TimeoutSeconds = ts;
                cfg.AgentToken = s["ArchiveOnlineOpen:AgentToken"];
                if (!string.IsNullOrWhiteSpace(s["ArchiveOnlineOpen:WopiViewerUrlSrc"])) cfg.WopiViewerUrlSrc = s["ArchiveOnlineOpen:WopiViewerUrlSrc"]!.Trim();
                if (!string.IsNullOrWhiteSpace(s["ArchiveOnlineOpen:PreviewMarker"])) cfg.PreviewMarker = s["ArchiveOnlineOpen:PreviewMarker"]!.Trim();
                if (!string.IsNullOrWhiteSpace(s["ArchiveOnlineOpen:DocPreviewBaseUrl"])) cfg.DocPreviewBaseUrl = s["ArchiveOnlineOpen:DocPreviewBaseUrl"]!.TrimEnd('/');
                cfg.DocPreviewApiKey = s["ArchiveOnlineOpen:DocPreviewApiKey"] ?? "";
                if (!string.IsNullOrWhiteSpace(s["ArchiveOnlineOpen:StageDir"])) cfg.StageDir = s["ArchiveOnlineOpen:StageDir"]!;
                if (int.TryParse(s["ArchiveOnlineOpen:StageTtlSeconds"], out var st)) cfg.StageTtlSeconds = st;
                if (int.TryParse(s["ArchiveOnlineOpen:StageSweepSeconds"], out var ss)) cfg.StageSweepSeconds = ss;
                if (int.TryParse(s["ArchiveOnlineOpen:StageMaxMb"], out var sm)) cfg.StageMaxMb = sm;
                if (!string.IsNullOrWhiteSpace(s["ArchiveOnlineOpen:StageKey"])) cfg.StageKey = s["ArchiveOnlineOpen:StageKey"]!.Trim();
                if (!string.IsNullOrWhiteSpace(s["ArchiveOnlineOpen:SomHost"])) cfg.SomHost = s["ArchiveOnlineOpen:SomHost"]!.TrimEnd('/');
            }
            catch { /* 配置读取失败按默认值：FailOpen=false（写拒绝、读放行） */ }
            return cfg;
        }
    }
}
