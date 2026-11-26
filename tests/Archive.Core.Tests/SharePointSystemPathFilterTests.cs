using System.Text;
using Archive.Core.Scan;
using Archive.Core.SharePoint;

namespace Archive.Core.Tests;

/// <summary>
/// 系统路径排除规则：归档的收尾动作是删源，误归档系统文件会破坏站点，因此这些规则必须稳定且可回归。
/// </summary>
public class SharePointSystemPathFilterTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Shared Documents/a.zip")]                                    // 非 server-relative
    [InlineData("/sites/x/_catalogs/masterpage/contoso.master")]              // 系统目录 _*
    [InlineData("/sites/x/_catalogs/wp/custom.webpart")]
    [InlineData("/sites/x/_layouts/15/start.aspx")]
    [InlineData("/sites/x/_vti_bin/_vti_aut/author.dll")]
    [InlineData("/sites/x/_private/settings.xml")]
    [InlineData("/sites/x/_t/1.png")]                                          // 缩略图缓存
    [InlineData("/sites/x/Shared Documents/Forms/AllItems.aspx")]              // 列表表单页
    [InlineData("/sites/x/Shared Documents/AllItems.aspx")]
    [InlineData("/sites/x/Shared Documents/DispForm.aspx")]
    [InlineData("/sites/x/Lists/TaxonomyHiddenList/AllItems.aspx")]            // 系统列表
    [InlineData("/sites/x/Lists/Form Templates/Forms/AllItems.aspx")]
    [InlineData("/sites/x/Lists/Announcements/Attachments/3/note.txt")]        // 列表项附件仓库
    [InlineData("/sites/x/Shared Documents/~$report.docx")]                    // Office 锁文件
    [InlineData("/sites/x/Shared Documents/draft.tmp")]
    [InlineData("/sites/x/Shared Documents/session.laccdb")]
    [InlineData("/sites/x/Shared Documents/Thumbs.db")]
    [InlineData("/sites/x/Shared Documents/Desktop.ini")]
    [InlineData("/sites/x/default.aspx")]                                      // 站点欢迎页（结构性）
    [InlineData("/sites/x/SitePages/Home.aspx")]                               // 站点页面（结构性）
    [InlineData("/sites/x/Pages/Default.aspx")]
    [InlineData("/sites/x/Shared Documents/analysis.xlsx.master")]             // 模板扩展名（结构性）
    public void IsSystemPath_ReturnsTrue(string url)
        => Assert.True(SharePointSystemPathFilter.IsSystemPath(url), url);

    [Theory]
    [InlineData("/sites/x/Shared Documents/report.docx")]                      // 用户内容
    [InlineData("/sites/x/Shared Documents/2024/data.zip")]
    [InlineData("/sites/x/Documents/archive/old.iso")]
    [InlineData("/sites/x/SiteAssets/app.js")]                                 // SiteAssets 属用户内容
    [InlineData("/sites/x/Style Library/custom.css")]
    [InlineData("/sites/x/SitePages/logo.png")]                                // 页面库里的非结构性文件仍可归档
    [InlineData("/sites/x/Shared Documents/Forms/quarterly-report.docx")]      // 名为 Forms 的用户子目录
    [InlineData("/sites/x/Lists/Announcements/Attachments/note.txt")]          // 非数字段，不按附件仓库处理
    [InlineData("/sites/x/财务归档/2020/report.pdf")]                          // 中文路径
    public void IsSystemPath_ReturnsFalse(string url)
        => Assert.False(SharePointSystemPathFilter.IsSystemPath(url, out var reason), $"{url} → {reason}");

    [Fact]
    public void IsSystemPath_ReportsReason()
    {
        Assert.True(SharePointSystemPathFilter.IsSystemPath("/sites/x/_catalogs/masterpage/a.master", out var reason));
        Assert.Contains("_catalogs", reason);
    }

    [Fact]
    public async Task Scanner_NeverQueuesSystemPaths_EvenWhenConditionsMatch()
    {
        var root = Path.Combine(Path.GetTempPath(), "arcsys_" + Guid.NewGuid().ToString("N"));
        try
        {
            var gateway = new LocalFileSharePointGateway(root);
            var now = new DateTime(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc);
            var old = now.AddDays(-400);

            void Put(string sru, long len)
            {
                gateway.PutFile(sru, Encoding.ASCII.GetBytes("x"));
                gateway.Configure(sru, o => { o.Length = len; o.ModifiedUtc = old; });
            }

            Put("/sites/x/Shared Documents/keep.zip", 60L * 1024 * 1024);
            Put("/sites/x/_catalogs/masterpage/system.zip", 60L * 1024 * 1024);
            Put("/sites/x/Shared Documents/Forms/AllItems.aspx", 60L * 1024 * 1024);
            Put("/sites/x/Lists/Announcements/Attachments/3/note.zip", 60L * 1024 * 1024);

            var spec = new Archive.Core.Models.ArchivePolicySpec
            {
                PolicyId = 1,
                ScopeSiteUrl = "https://sp.local/sites/x",
                FolderServerRelativeUrl = "/sites/x",
                LastModifiedDays = 180,
                MinFileSizeBytes = 10L * 1024 * 1024,
                ExcludeProtected = true,
                ExcludeSystemPaths = true,
                RecentModifyGuardDays = 0
            };

            var scanner = new ArchiveCandidateScanner(gateway);
            var candidates = await scanner.ScanAsync(spec, now);

            Assert.Equal("/sites/x/Shared Documents/keep.zip", Assert.Single(candidates).File.ServerRelativeUrl);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
