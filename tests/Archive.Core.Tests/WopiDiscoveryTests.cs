using System.Xml.Linq;
using Archive.Core.Open;

namespace Archive.Core.Tests;

/// <summary>
/// WOPI Discovery XML：SharePoint 靠它认识"我们是一个只读查看器"。
/// 结构错了绑定就会失败（New-SPWOPIBinding 会直接报错），所以这里把关键约束固定下来。
/// </summary>
public class WopiDiscoveryTests
{
    private const string Viewer = "http://docpreview.local/?WOPISrc=";
    private static string Xml() => WopiDiscovery.Build(Viewer, "internal-http",
        "BLOBVALUE", "MODULUS", "AQAB");

    [Fact]
    public void Build_ProducesValidXml_WithInternalHttpZone()
    {
        var doc = XDocument.Parse(Xml());
        var zone = doc.Root!.Elements("net-zone").Single();
        Assert.Equal("internal-http", zone.Attribute("name")!.Value);
    }

    /// <summary>
    /// proof-key 是硬要求：2026-09-21 实测，缺它时 New-SPWOPIBinding 直接报"提供的 XML 无效"。
    /// </summary>
    [Fact]
    public void Build_EmitsProofKey_WithValueModulusExponent()
    {
        var doc = XDocument.Parse(Xml());
        var key = doc.Root!.Elements("proof-key").Single();
        Assert.Equal("BLOBVALUE", key.Attribute("value")!.Value);
        Assert.Equal("MODULUS", key.Attribute("modulus")!.Value);
        Assert.Equal("AQAB", key.Attribute("exponent")!.Value);
        Assert.NotNull(key.Attribute("oldvalue"));
        Assert.NotNull(key.Attribute("oldmodulus"));
        Assert.NotNull(key.Attribute("oldexponent"));
    }

    [Fact]
    public void Build_DeclaresViewAction_ForOfficeAndPdf()
    {
        var doc = XDocument.Parse(Xml());
        var apps = doc.Root!.Elements("net-zone").Single().Elements("app").ToList();
        Assert.Equal(4, apps.Count);                                  // Word / Excel / PowerPoint / PDF
        foreach (var app in apps)
        {
            var action = app.Elements("action").Single();
            Assert.Equal("view", action.Attribute("name")!.Value);     // 只读：不声明 edit
            Assert.Equal(Viewer, action.Attribute("urlsrc")!.Value);
            Assert.False(string.IsNullOrWhiteSpace(action.Attribute("ext")!.Value));
        }
        Assert.Contains(apps, a => a.Attribute("name")!.Value == "PDF");
    }

    [Fact]
    public void Build_LeavesEditUndefined_SoOfficeOnlineKeepsEditing()
    {
        var xml = Xml();
        Assert.DoesNotContain("name=\"edit\"", xml);
    }
}
