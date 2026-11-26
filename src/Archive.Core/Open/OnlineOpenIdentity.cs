using System;
using System.Linq;

namespace Archive.Core.Open
{
    /// <summary>
    /// 只读代理的"请求用户"解析（PRD v3 R8/R11、A16）。
    ///
    /// 现场事故（2026-09-19）：HttpModule 注册在 **BeginRequest** 阶段，此时 ASP.NET 的认证模块尚未运行、
    /// <c>HttpContext.User</c> 为空，于是模块转发给中心的请求不带 X-User，中心按设计返回 401
    /// （"打开归档内容需要 Windows/AD 身份认证"）——表现是"WebDAV/浏览器打不开归档文档"。
    /// 修正：优先用 <c>HttpContext.User</c>，为空时退回 IIS 级身份 <c>HttpRequest.LogonUserIdentity</c>
    /// （它在 BeginRequest 就已可用），并把匿名账号（IUSR / ANONYMOUS）视为未认证。
    /// </summary>
    public static class OnlineOpenIdentity
    {
        private static readonly string[] AnonymousMarkers = { "IUSR", "ANONYMOUS", "USR_ANON" };

        /// <summary>返回有效登录名；匿名/缺失返回 null。</summary>
        public static string? Resolve(string? contextUser, string? iisLogonUser)
        {
            if (!IsAnonymous(contextUser)) return contextUser;
            if (!IsAnonymous(iisLogonUser)) return iisLogonUser;
            return null;
        }

        public static bool IsAnonymous(string? name)
            => string.IsNullOrWhiteSpace(name)
               || AnonymousMarkers.Any(m => name!.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0);
    }
}
