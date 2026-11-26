#if SHAREPOINT_SOM
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Archive.Core.Abstractions;
using Archive.Core.Models;
using Microsoft.SharePoint;
using Microsoft.SharePoint.Administration;

namespace Archive.Agent
{
    /// <summary>
    /// 基于 SharePoint Server Object Model 的真实网关。
    /// 仅在 Farm 服务器、定义 SHAREPOINT_SOM 编译符号并引用 Microsoft.SharePoint.dll 时编译。
    /// </summary>
    public sealed partial class SomSharePointGateway : ISharePointGateway, ISharePointFileEnumerator
    {
        public Task<SharePointFileInfo?> GetFileInfoAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
        {
            using (var site = new SPSite(siteUrl))
            using (var web = site.OpenWeb())
            {
                var file = ResolveFile(web, serverRelativeUrl);
                if (file == null || !file.Exists) return Task.FromResult<SharePointFileInfo?>(null);
                return Task.FromResult<SharePointFileInfo?>(MapFile(siteUrl, web, file));
            }
        }

        /// <summary>
        /// 解析文件：既支持**Web 相对路径**，也支持**站点服务器相对路径**（/sites/xxx/...）。
        ///
        /// 现场事故（2026-09-22）：快速扫描上报的候选 URL 是站点服务器相对路径，
        /// 而 `web.GetFile(服务器相对路径)` 在 OpenWeb() 打开的根 Web 上解析不到，
        /// 导致 R5 复核闸门把**每一个候选**都判成"文件不存在（扫描后已被移动/删除）"，
        /// 表现为"数据库快速扫描能出候选、却一个文件都归档不了"（复核通过恒为 0）。
        /// 这里先按原样解析，失败再用绝对 URL 重试，两种写法都能命中。
        /// </summary>
        private static SPFile? ResolveFile(SPWeb web, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            SPFile? direct = null;
            try
            {
                if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return web.GetFile(url);
                direct = web.GetFile(url);
                if (direct != null && direct.Exists) return direct;
            }
            catch { /* 落到下面的绝对 URL 重试 */ }

            try
            {
                var absolute = new Uri(new Uri(web.Site.Url), url).AbsoluteUri;
                return web.GetFile(absolute);
            }
            catch { return direct; }
        }

        public Task<Stream> OpenReadAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
            => Task.FromResult<Stream>(SharePointFileReadStream.Open(siteUrl, serverRelativeUrl));

        public Task WriteFileAsync(string siteUrl, string serverRelativeUrl, Stream content, bool overwrite, CancellationToken ct = default)
        {
            using (var site = new SPSite(siteUrl))
            using (var web = site.OpenWeb())
            {
                var folderUrl = FolderOf(serverRelativeUrl);
                var folder = web.GetFolder(folderUrl);
                if (folder == null || !folder.Exists)
                    throw new DirectoryNotFoundException("SharePoint 文件夹不存在: " + folderUrl);

                if (!overwrite)
                {
                    var existing = web.GetFile(serverRelativeUrl);
                    if (existing != null && existing.Exists)
                        throw new IOException("目标已存在: " + serverRelativeUrl);
                }

                var file = folder.Files.Add(serverRelativeUrl, content, overwrite);
                file.Update();
                if (file.Item != null) file.Item.Update();
                return Task.CompletedTask;
            }
        }

        public Task DeleteFileAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
        {
            using (var site = new SPSite(siteUrl))
            using (var web = site.OpenWeb())
            {
                var file = web.GetFile(serverRelativeUrl);
                if (file != null && file.Exists) file.Delete();
                return Task.CompletedTask;
            }
        }

        public Task<bool> ExistsAsync(string siteUrl, string serverRelativeUrl, CancellationToken ct = default)
        {
            using (var site = new SPSite(siteUrl))
            using (var web = site.OpenWeb())
            {
                var file = web.GetFile(serverRelativeUrl);
                return Task.FromResult(file != null && file.Exists);
            }
        }

        public Task<string> CreateShortcutAsync(ShortcutInfo info, CancellationToken ct = default)
        {
            using (var site = new SPSite(info.SiteUrl))
            using (var web = site.OpenWeb())
            {
                var folder = web.GetFolder(info.ListServerRelativeUrl);
                if (folder == null || !folder.Exists)
                    throw new DirectoryNotFoundException("SharePoint 文件夹不存在: " + info.ListServerRelativeUrl);

                // PRD v3 R8：默认"保原名占位"（ReadOnlyProxy/RecallOnly），真实内容由 WFE 只读代理提供
                var proxyMode = string.Equals(info.Mode, Archive.Core.Open.PlaceholderModes.ReadOnlyProxy, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(info.Mode, Archive.Core.Open.PlaceholderModes.RecallOnly, StringComparison.OrdinalIgnoreCase);
                var leaf = Archive.Core.Open.ArchivePlaceholderPlan.BuildFileName(
                    string.IsNullOrWhiteSpace(info.FileName) ? info.Title : info.FileName) + (proxyMode ? string.Empty : ".url");
                var shortcutUrl = Archive.Core.Open.ArchivePlaceholderPlan.BuildPlaceholderUrl(info.ListServerRelativeUrl,
                    string.IsNullOrWhiteSpace(info.FileName) ? info.Title : info.FileName, info.Mode);
                var text = proxyMode
                    ? Archive.Core.Open.ArchivePlaceholderPlan.BuildContent(new Archive.Core.Open.PlaceholderInfo
                    {
                        ArchiveId = info.ArchiveId, FileName = leaf, OriginalSize = info.OriginalSize,
                        Sha256 = info.Sha256, ArchivedAtUtc = info.ArchivedAtUtc, Mode = info.Mode,
                        OpenUrl = info.OpenUrl, RestoreUrl = info.RestoreUrl
                    })
                    : "[InternetShortcut]\r\n"
                      + "URL=" + info.RestoreUrl + "\r\n"
                      + "; Archived=" + info.ArchivedAtUtc.ToString("o") + "\r\n"
                      + "; ArchiveId=" + info.ArchiveId + "\r\n"
                      + "; OriginalSize=" + info.OriginalSize + "\r\n";
                var bytes = Encoding.UTF8.GetBytes(text);
                var file = folder.Files.Add(shortcutUrl, bytes, true);
                file.Update();
                if (file.Item != null) file.Item.Update();
                info.CreatedShortcutUrl = shortcutUrl;
                return Task.FromResult(shortcutUrl);
            }
        }

        public Task RemoveShortcutAsync(string siteUrl, string shortcutUrl, CancellationToken ct = default)
            => DeleteFileAsync(siteUrl, shortcutUrl, ct);

        public Task<bool> UserHasAccessAsync(string siteUrl, string serverRelativeUrl, string userLogin, CancellationToken ct = default)
        {
            using (var site = new SPSite(siteUrl))
            using (var web = site.OpenWeb())
            {
                try
                {
                    var mask = SPBasePermissions.OpenItems | SPBasePermissions.ViewListItems;
                    // 登录名可能是 DOMAIN\user，也可能是 SharePoint 声明格式（i:0#.w|domain\user）。
                    // 直接喂给 DoesUserHavePermissions(string) 在声明式 Web 应用上会判 false
                    // （现场实测 2026-09-19：SOM 版 Agent 执行还原报 PermissionDenied/用户无目标库访问权限）。
                    if (string.IsNullOrWhiteSpace(userLogin))
                    {
                        // 身份不可解析（中心未下发请求人 / 下发的是 AgentId 等非用户标识）：
                        // 退化为检查"当前服务账号"权限。用户级权限校验在中心受理还原请求时已完成
                        // （PRD v3 R9/R11），这里不能因为解析不出身份就阻断服务账号的合法还原。
                        return Task.FromResult(web.DoesUserHavePermissions(mask));
                    }
                    // 现场缺陷（2026-09-23，真机复现）：**下发了请求人但解析不出来**时，
                    // 老代码也走上面那条"退化为服务账号权限"的分支 —— 于是任意无权限/不存在的请求人
                    // 都能借服务账号的权限把归档文件还原回库。实测：以 `INSIGHT\codex-noperm` 发起还原，
                    // 中心受理 → Agent 放行 → job 23812 Completed、文件被还原（越权成功）。
                    // 正确语义：**给了身份就必须验得动**；验不动（EnsureUser 失败）一律拒绝。
                    SPUser? user = null;
                    try { user = web.EnsureUser(userLogin); } catch { user = null; }
                    if (user == null)
                    {
                        return Task.FromResult(false);
                    }
                    if (user.IsSiteAdmin) return Task.FromResult(true);   // 站点集管理员直接放行
                    var effective = web.GetUserEffectivePermissions(user.LoginName);
                    return Task.FromResult((effective & mask) == mask);
                }
                catch
                {
                    return Task.FromResult(false);
                }
            }
        }

        public async Task<IReadOnlyList<SharePointFileInfo>> ListFilesAsync(string siteUrl, string folderServerRelativeUrl, CancellationToken ct = default)
        {
            var result = new List<SharePointFileInfo>();
            await EnumerateFilesAsync(siteUrl, folderServerRelativeUrl, (file, _) =>
            {
                result.Add(file);
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);
            return result;
        }

        public async Task EnumerateFilesAsync(
            string siteUrl,
            string folderServerRelativeUrl,
            Func<SharePointFileInfo, CancellationToken, Task> onFile,
            CancellationToken ct = default)
        {
            if (onFile == null) throw new ArgumentNullException(nameof(onFile));

            using (var site = new SPSite(siteUrl))
            using (var web = site.OpenWeb())
            {
                var folder = web.GetFolder(folderServerRelativeUrl);
                if (folder != null && folder.Exists)
                {
                    var list = TryGetContainingList(web, folder);
                    if (list == null)
                    {
                        await EnumerateFolderFilesFallbackAsync(siteUrl, web, folder, onFile, ct).ConfigureAwait(false);
                        return;
                    }

                    var query = new SPQuery
                    {
                        Folder = folder,
                        RowLimit = 2000,
                        ViewAttributes = "Scope=\"Recursive\"",
                        Query = "<Where><Eq><FieldRef Name=\"FSObjType\"/><Value Type=\"Integer\">0</Value></Eq></Where>"
                    };

                    SPListItemCollectionPosition position = null;
                    do
                    {
                        ct.ThrowIfCancellationRequested();
                        query.ListItemCollectionPosition = position;
                        var items = list.GetItems(query);
                        foreach (SPListItem item in items)
                        {
                            ct.ThrowIfCancellationRequested();
                            var file = item.File;
                            if (file == null || !file.Exists) continue;
                            if (file.Name.EndsWith(".url", StringComparison.OrdinalIgnoreCase)) continue;
                            await onFile(MapFile(siteUrl, web, file), ct).ConfigureAwait(false);
                        }

                        position = items.ListItemCollectionPosition;
                    } while (position != null);
                }
            }
        }

        /// <summary>
        /// 用 SPAuditQuery 读取 [sinceUtc, untilUtc) 的审计条目。
        /// 前提：该 Site Collection 已开启审计（site.Audit.AuditFlags 含相应事件）。
        /// 注意：审计时间在 SP 内以 UTC 存储；UserId → 登录名需经 site.RootWeb 解析。
        /// </summary>
        public Task<IReadOnlyList<SharePointAuditEntry>> QueryAuditEntriesAsync(
            string siteUrl, DateTime sinceUtc, DateTime untilUtc, int maxRows, CancellationToken ct = default)
        {
            var result = new List<SharePointAuditEntry>();
            using (var site = new SPSite(siteUrl))
            {
                var query = new SPAuditQuery(site);
                query.SetRangeStart(sinceUtc.ToLocalTime()); // SPAuditQuery 用本地时间区间
                query.SetRangeEnd(untilUtc.ToLocalTime());

                var entries = site.Audit.GetEntries(query);
                var rootWeb = site.RootWeb;
                var count = 0;
                foreach (SPAuditEntry e in entries)
                {
                    if (count++ >= maxRows) break;
                    string login = null;
                    try { login = rootWeb.AllUsers.GetByID(e.UserId).LoginName; } catch { /* 用户可能已删除 */ }

                    result.Add(new SharePointAuditEntry
                    {
                        SiteId = e.SiteId,
                        WebId = null,
                        ListId = null,
                        ItemId = null,
                        ItemType = e.ItemType.ToString(),
                        EventType = e.Event.ToString(),
                        EventName = e.EventName,
                        UserLogin = ClaimsTrim(login),
                        OccurredUtc = Archive.Core.Access.SharePointAuditTime.ToUtc(e.Occurred),
                        DocLocation = e.DocLocation,
                        EventData = e.EventData,
                        SourceName = e.SourceName,
                        MachineName = e.MachineName
                    });
                }
            }
            return Task.FromResult<IReadOnlyList<SharePointAuditEntry>>(result);
        }

        /// <summary>声明账号去前缀（i:0#.w|domain\user → domain\user）。</summary>
        private static string ClaimsTrim(string login)
        {
            if (string.IsNullOrEmpty(login)) return login;
            var bar = login.LastIndexOf('|');
            return bar >= 0 && bar < login.Length - 1 ? login.Substring(bar + 1) : login;
        }

        private static SharePointFileInfo MapFile(string siteUrl, SPWeb web, SPFile file)
        {
            var item = file.Item;
            return new SharePointFileInfo
            {
                SiteUrl = siteUrl,
                WebId = web.ID,
                ListId = item?.ParentList?.ID ?? Guid.Empty,
                ItemId = item?.ID ?? 0,
                FileUniqueId = file.UniqueId,
                ServerRelativeUrl = file.ServerRelativeUrl,
                FileName = file.Name,
                Length = file.Length,
                ContentType = item?.ContentType?.Name ?? "Document",
                Author = FieldToString(item, "Author"),
                Editor = FieldToString(item, "Editor"),
                CreatedUtc = ToUtc(file.TimeCreated),
                ModifiedUtc = ToUtc(file.TimeLastModified),
                IsCheckedOut = file.CheckOutType != SPFile.SPCheckOutType.None,
                IsLocked = file.LockType != SPFile.SPLockType.None,
                IsRecord = false,
                HasLegalHold = false,
                IsIrmProtected = item?.ParentList?.IrmEnabled ?? false,
                HasPendingWorkflow = item != null && item.Workflows != null && item.Workflows.Count > 0
            };
        }

        private static DateTime ToUtc(DateTime value)
            => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

        private static string? FieldToString(SPListItem? item, string fieldName)
        {
            if (item == null || !item.Fields.ContainsField(fieldName)) return null;
            var value = item[fieldName];
            if (value == null) return null;
            var s = value.ToString();
            var marker = ";#";
            var idx = s.IndexOf(marker, StringComparison.Ordinal);
            return idx >= 0 && idx + marker.Length < s.Length ? s.Substring(idx + marker.Length) : ClaimsTrim(s);
        }

        private static SPList TryGetContainingList(SPWeb web, SPFolder folder)
        {
            try
            {
                if (folder.ParentListId != Guid.Empty)
                    return web.Lists[folder.ParentListId];
            }
            catch { }

            try { return folder.Item != null ? folder.Item.ParentList : null; }
            catch { return null; }
        }

        private static async Task EnumerateFolderFilesFallbackAsync(
            string siteUrl,
            SPWeb web,
            SPFolder folder,
            Func<SharePointFileInfo, CancellationToken, Task> onFile,
            CancellationToken ct)
        {
            foreach (SPFile file in folder.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (file.Name.EndsWith(".url", StringComparison.OrdinalIgnoreCase)) continue;
                if (file.Exists)
                    await onFile(MapFile(siteUrl, web, file), ct).ConfigureAwait(false);
            }
            foreach (SPFolder child in folder.SubFolders)
            {
                ct.ThrowIfCancellationRequested();
                if (child.Exists)
                    await EnumerateFolderFilesFallbackAsync(siteUrl, web, child, onFile, ct).ConfigureAwait(false);
            }
        }

        private static string FolderOf(string serverRelativeUrl)
        {
            var i = serverRelativeUrl.LastIndexOf('/');
            return i > 0 ? serverRelativeUrl.Substring(0, i) : serverRelativeUrl;
        }

        private static string SafeName(string title)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) title = title.Replace(c, '_');
            return title;
        }

        private sealed class SharePointFileReadStream : Stream
        {
            private readonly SPSite _site;
            private readonly SPWeb _web;
            private readonly Stream _inner;

            private SharePointFileReadStream(SPSite site, SPWeb web, Stream inner)
            {
                _site = site;
                _web = web;
                _inner = inner;
            }

            public static SharePointFileReadStream Open(string siteUrl, string serverRelativeUrl)
            {
                var site = new SPSite(siteUrl);
                SPWeb? web = null;
                Stream? stream = null;
                try
                {
                    web = site.OpenWeb();
                    var file = web.GetFile(serverRelativeUrl);
                    if (file == null || !file.Exists)
                        throw new FileNotFoundException("SharePoint 文件不存在", serverRelativeUrl);
                    stream = file.OpenBinaryStream();
                    return new SharePointFileReadStream(site, web, stream);
                }
                catch
                {
                    stream?.Dispose();
                    web?.Dispose();
                    site.Dispose();
                    throw;
                }
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }
            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                    _web.Dispose();
                    _site.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }
}
#endif
