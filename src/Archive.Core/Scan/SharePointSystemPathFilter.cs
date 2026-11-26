using System;
using System.Collections.Generic;
using System.IO;

namespace Archive.Core.Scan
{
    /// <summary>
    /// SharePoint 系统路径过滤。命中的路径属于 SharePoint 自身基础设施，任何归档策略都不允许归档，
    /// 因为「归档」的收尾动作是删源 + 建占位，误删系统文件会直接破坏站点。
    ///
    /// 与扫描来源无关：SOM 枚举（Agent）与 content DB 快速扫描都必须先过这一关，
    /// 所以本类只依赖 server-relative URL 字符串，不依赖任何 SharePoint 程序集。
    ///
    /// 默认排除（硬规则，策略不可放开）：
    ///  - 空路径 / 非 server-relative 路径；
    ///  - 任意路径段以 "_" 开头（_catalogs、_cts、_layouts、_vti_bin、_private、_t、_w…）；
    ///  - 列表表单页（Forms/*.aspx 及 AllItems.aspx / DispForm.aspx / EditForm.aspx / NewForm.aspx…）；
    ///  - 已知系统列表（Lists/Form Templates、Lists/Workflow History、Lists/TaxonomyHiddenList…）；
    ///  - 列表项附件仓库（…/Attachments/<数字>/…，属于列表项而非文档库文件）；
    ///  - 临时与锁文件（~$*、*.tmp、*.temp、*.lck、*.laccdb、Thumbs.db、Desktop.ini…）。
    ///
    /// 不排除（属于用户内容，需要时由策略 ExcludePaths 显式排除）：
    ///  Shared Documents、Documents、SiteAssets、Style Library、SitePages、Pages、Images 等。
    /// </summary>
    public static class SharePointSystemPathFilter
    {
        /// <summary>已知系统列表内部名（路径形态 Lists/&lt;name&gt;）。</summary>
        private static readonly HashSet<string> SystemListNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Form Templates",
            "Workflow History",
            "Workflow Tasks",
            "User Information List",
            "TaxonomyHiddenList",
            "Maintenance Log Library",
            "Content and Structure Reports",
            "PublishedFeed"
        };

        /// <summary>系统表单页文件名（列表/文档库的 Forms 页）。</summary>
        private static readonly HashSet<string> SystemFormPageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AllItems.aspx",
            "DispForm.aspx",
            "DisplayForm.aspx",
            "EditForm.aspx",
            "NewForm.aspx",
            "Upload.aspx",
            "Repair.aspx",
            "WebFldr.aspx",
            "ModView.aspx",
            "ModifyView.aspx",
            "RssFeed.aspx"
        };

        /// <summary>临时/锁文件前缀。</summary>
        private static readonly string[] TempFilePrefixes = { "~$", "~" };

        /// <summary>临时/锁文件扩展名。</summary>
        private static readonly HashSet<string> TempExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".tmp",
            ".temp",
            ".$$$",
            ".lck",
            ".lock",
            ".laccdb"
        };

        /// <summary>操作系统/Office 产生的系统文件。</summary>
        private static readonly HashSet<string> TempFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Thumbs.db",
            "ehthumbs.db",
            "Desktop.ini",
            ".DS_Store"
        };

        /// <summary>
        /// 结构性网页/模板/解决方案扩展名：这些文件被删除会直接破坏站点结构（页面、母版、Web 部件、解决方案），
        /// 属于"硬保护"，不因策略 IncludeExtensions 而放开。
        /// 实测依据：真实内容库里站点根目录与 SitePages/Pages 下存在此类文件（如 default.aspx）。
        /// </summary>
        private static readonly HashSet<string> StructuralExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".aspx",
            ".master",
            ".ashx",
            ".asmx",
            ".svc",
            ".webpart",
            ".dwp",
            ".stp",
            ".wsp",
            ".spfont"
        };

        /// <summary>是否系统路径（硬规则）。</summary>
        public static bool IsSystemPath(string? serverRelativeUrl) => IsSystemPath(serverRelativeUrl, out _);

        /// <summary>是否系统路径（硬规则），并给出判定原因（用于日志与审计）。</summary>
        public static bool IsSystemPath(string? serverRelativeUrl, out string reason)
        {
            reason = string.Empty;

            if (string.IsNullOrWhiteSpace(serverRelativeUrl))
            {
                reason = "空路径";
                return true;
            }

            var path = serverRelativeUrl!.Replace('\\', '/').Trim();
            if (path.Length == 0 || path[0] != '/')
            {
                reason = "非 server-relative 路径";
                return true;
            }

            var segments = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                reason = "无路径段";
                return true;
            }

            var fileName = segments[segments.Length - 1];

            // —— 目录段规则 ——
            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment.Length == 0) continue;

                if (segment[0] == '_')
                {
                    reason = "系统文件夹 " + segment;
                    return true;
                }

                if (string.Equals(segment, "Lists", StringComparison.OrdinalIgnoreCase)
                    && i + 1 < segments.Length
                    && SystemListNames.Contains(segments[i + 1]))
                {
                    reason = "系统列表 " + segments[i + 1];
                    return true;
                }

                if (string.Equals(segment, "Attachments", StringComparison.OrdinalIgnoreCase)
                    && i + 1 < segments.Length
                    && IsAllDigits(segments[i + 1]))
                {
                    reason = "列表项附件仓库";
                    return true;
                }
            }

            // —— 表单页规则（列表 Forms 目录 + 已知系统页名）——
            if (SystemFormPageNames.Contains(fileName))
            {
                reason = "系统表单页 " + fileName;
                return true;
            }

            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (string.Equals(segments[i], "Forms", StringComparison.OrdinalIgnoreCase)
                    && fileName.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase))
                {
                    reason = "列表表单页 Forms/" + fileName;
                    return true;
                }
            }

            // —— 临时/锁文件规则 ——
            foreach (var prefix in TempFilePrefixes)
            {
                if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    reason = "临时/锁文件 " + fileName;
                    return true;
                }
            }

            var extension = Path.GetExtension(fileName);
            if (!string.IsNullOrEmpty(extension) && StructuralExtensions.Contains(extension))
            {
                reason = "结构性网页/模板文件 " + extension;
                return true;
            }

            if (!string.IsNullOrEmpty(extension) && TempExtensions.Contains(extension))
            {
                reason = "临时/锁文件扩展名 " + extension;
                return true;
            }

            if (TempFileNames.Contains(fileName))
            {
                reason = "操作系统文件 " + fileName;
                return true;
            }

            return false;
        }

        private static bool IsAllDigits(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            foreach (var c in value)
                if (c < '0' || c > '9') return false;
            return true;
        }
    }
}
