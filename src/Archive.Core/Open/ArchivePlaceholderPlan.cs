using System;
using System.Globalization;

namespace Archive.Core.Open
{
    /// <summary>占位信息（PRD v3 R8）。</summary>
    public sealed class PlaceholderInfo
    {
        public string ArchiveId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long OriginalSize { get; set; }
        public string? Sha256 { get; set; }
        public DateTime ArchivedAtUtc { get; set; }
        /// <summary>只读打开入口（中心 API，inline + Range）。</summary>
        public string? OpenUrl { get; set; }
        /// <summary>自助还原入口。</summary>
        public string? RestoreUrl { get; set; }
        public string Mode { get; set; } = PlaceholderModes.ReadOnlyProxy;
    }

    public static class PlaceholderModes
    {
        /// <summary>只读代理：占位保原名，内容由 WFE 模块按需从归档存储提供（推荐）。</summary>
        public const string ReadOnlyProxy = "ReadOnlyProxy";
        /// <summary>按需水合：打开时先还原回文档库再打开。</summary>
        public const string RecallOnly = "RecallOnly";
    }

    /// <summary>
    /// 占位文件规划（PRD v3 R8）：
    ///  - 保留原文件名与扩展名（不再用 .url：WebDAV 与 OOS 都认不出它，原名也会丢失）；
    ///  - 占位内容带魔术头便于 WFE 模块快速识别（权威判定仍以中心归档索引为准）；
    ///  - 真实内容由只读代理提供，占位本身只是"这是一个已归档文档"的标记。
    /// </summary>
    public static class ArchivePlaceholderPlan
    {
        public const string MagicHeader = "[SPS-ARCHIVED-V1]";

        /// <summary>占位文件名 = 原文件名（保原名与扩展名）。</summary>
        public static string BuildFileName(string? originalFileName)
        {
            var name = (originalFileName ?? string.Empty).Trim();
            if (name.Length == 0) return "archived-document.placeholder";
            foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }

        /// <summary>占位项 server-relative URL（网关与执行器共用同一算法，避免两处不一致）。</summary>
        public static string BuildPlaceholderUrl(string? listServerRelativeUrl, string? fileName, string? mode)
        {
            var folder = (listServerRelativeUrl ?? string.Empty).TrimEnd('/');
            var proxyMode = string.Equals(mode, PlaceholderModes.ReadOnlyProxy, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(mode, PlaceholderModes.RecallOnly, StringComparison.OrdinalIgnoreCase)
                            || string.IsNullOrWhiteSpace(mode);
            var leaf = proxyMode ? BuildFileName(fileName) : BuildFileName(fileName) + ".url";
            return folder + "/" + leaf;
        }

        public static string BuildContent(PlaceholderInfo info)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(MagicHeader);
            sb.AppendLine("ArchiveId=" + info.ArchiveId);
            sb.AppendLine("FileName=" + info.FileName);
            sb.AppendLine("OriginalSize=" + info.OriginalSize.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("Sha256=" + (info.Sha256 ?? string.Empty));
            sb.AppendLine("ArchivedAtUtc=" + info.ArchivedAtUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
            sb.AppendLine("Mode=" + info.Mode);
            sb.AppendLine("OpenUrl=" + (info.OpenUrl ?? string.Empty));
            sb.AppendLine("RestoreUrl=" + (info.RestoreUrl ?? string.Empty));
            sb.AppendLine("Note=该文档已归档。在线打开为只读；如需编辑请先还原。");
            return sb.ToString();
        }

        /// <summary>
        /// 只判断"内容像不像我们的占位"（不要求解析出完整字段）。
        /// 用途：FastScan 复核时读文件头，避免把占位又当成普通文档归档一遍。
        /// </summary>
        public static bool LooksLikePlaceholder(string? head)
            => !string.IsNullOrEmpty(head)
               && head!.IndexOf(MagicHeader, StringComparison.Ordinal) >= 0;

        /// <summary>识别占位内容（WFE 模块快速路径）。</summary>
        public static bool TryParse(string? content, out PlaceholderInfo? info)
        {
            info = null;
            if (string.IsNullOrWhiteSpace(content)) return false;
            var text = content!;
            if (text.IndexOf(MagicHeader, StringComparison.Ordinal) != 0) return false;

            var result = new PlaceholderInfo();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line.Substring(0, eq);
                var value = line.Substring(eq + 1);
                switch (key)
                {
                    case "ArchiveId": result.ArchiveId = value; break;
                    case "FileName": result.FileName = value; break;
                    case "OriginalSize": long.TryParse(value, out var size); result.OriginalSize = size; break;
                    case "Sha256": result.Sha256 = value; break;
                    case "ArchivedAtUtc":
                        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var at);
                        result.ArchivedAtUtc = at; break;
                    case "Mode": result.Mode = value; break;
                    case "OpenUrl": result.OpenUrl = value; break;
                    case "RestoreUrl": result.RestoreUrl = value; break;
                }
            }
            if (result.ArchiveId.Length == 0) return false;
            info = result;
            return true;
        }
    }
}
