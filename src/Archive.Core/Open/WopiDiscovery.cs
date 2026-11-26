using System.Text;

namespace Archive.Core.Open
{
    /// <summary>
    /// 作为 WOPI **应用（查看器）** 对外提供的 Discovery XML。
    ///
    /// 为什么需要它：SharePoint 只有在农场里存在 WOPI 绑定的前提下才会把"在浏览器中打开"
    /// 变成一次浏览器跳转（WopiFrame.aspx → 帧到 WOPI 应用页面）。而绑定（New-SPWOPIBinding）
    /// 会先来拉 <c>http://&lt;ServerName&gt;/hosting/discovery</c>（[MS-WOPI] 规定固定路径）。
    /// 所以我们的服务必须能出这份 XML —— 它同时是所有"WOPI 路线"方案的第一步。
    ///
    /// 只声明 **view** 动作（只读预览）：归档文档本来就不允许编辑，编辑继续留给 Office Online Server。
    /// </summary>
    public static class WopiDiscovery
    {
        /// <summary>Office 文档 + PDF 的扩展名分组（按应用名给出，便于阅读与排查）。</summary>
        /// <summary>
        /// 先只声明"现代 OOXML + PDF"这些我们确实能渲染的类型：老二进制格式（doc/xls/ppt）走我们
        /// 反而会退化，交给 Office Online 更合适。
        /// </summary>
        private static readonly (string App, string Exts)[] Apps =
        {
            ("Word",       "docx;docm;dotx"),
            ("Excel",      "xlsx;xlsm"),
            ("PowerPoint", "pptx;pptm"),
            ("PDF",        "pdf")
        };

        /// <summary>
        /// 生成 Discovery XML。<paramref name="viewerUrlSrc"/> 是查看器页面地址，
        /// 约定以 <c>?WOPISrc=</c> 结尾（SharePoint 会把编码后的文件地址与 access_token 拼在后面）。
        ///
        /// <para>
        /// <b>必须有 proof-key</b>：标准 discovery（[MS-WOPI] 的样例、OOS 实际输出）在 net-zone 之后
        /// 带一个 <c>&lt;proof-key&gt;</c>（WOPI 客户端的 RSA 公钥：value 是 CAPI PUBLICKEYBLOB 的 base64，
        /// 另带 modulus/exponent）。缺了它 SP 会直接拒绝：<c>New-SPWOPIBinding … 因为提供的 XML 无效</c>
        /// （2026-09-21 在 2016 农场上实测）。
        /// </para>
        /// </summary>
        public static string Build(string viewerUrlSrc, string zone, string proofKeyValue,
            string proofKeyModulus, string proofKeyExponent, string oldProofKeyValue = "",
            string oldProofKeyModulus = "", string oldProofKeyExponent = "", string favIconUrl = "")
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
            sb.Append("<wopi-discovery>\n");
            sb.Append("  <net-zone name=\"").Append(Escape(zone)).Append("\">\n");
            foreach (var (app, exts) in Apps)
            {
                sb.Append("    <app name=\"").Append(Escape(app)).Append('"');
                if (!string.IsNullOrEmpty(favIconUrl)) sb.Append(" favIconUrl=\"").Append(Escape(favIconUrl)).Append('"');
                sb.Append(" checkLicense=\"false\">\n");
                sb.Append("      <action name=\"view\" ext=\"").Append(Escape(exts))
                  .Append("\" default=\"true\" urlsrc=\"").Append(Escape(viewerUrlSrc)).Append("\"/>\n");
                sb.Append("    </app>\n");
            }
            sb.Append("  </net-zone>\n");
            sb.Append("  <proof-key oldvalue=\"").Append(Escape(oldProofKeyValue))
              .Append("\" value=\"").Append(Escape(proofKeyValue))
              .Append("\" modulus=\"").Append(Escape(proofKeyModulus))
              .Append("\" exponent=\"").Append(Escape(proofKeyExponent))
              .Append("\" oldmodulus=\"").Append(Escape(oldProofKeyModulus))
              .Append("\" oldexponent=\"").Append(Escape(oldProofKeyExponent)).Append("\"/>\n");
            sb.Append("</wopi-discovery>\n");
            return sb.ToString();
        }

        private static string Escape(string v) => v
            .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }
}
