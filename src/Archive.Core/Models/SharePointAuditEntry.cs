using System;

namespace Archive.Core.Models
{
    /// <summary>
    /// SharePoint 审计日志条目（对应 SPAuditEntry，设计文档审计采集）。
    /// 这是"用户对内容做了什么动作"的权威记录——IIS 日志给不出对象级语义。
    /// 字段对齐 Microsoft.SharePoint.SPAuditEntry。
    /// </summary>
    public sealed class SharePointAuditEntry
    {
        public Guid SiteId { get; set; }
        public Guid? WebId { get; set; }
        public Guid? ListId { get; set; }
        public int? ItemId { get; set; }
        /// <summary>对象类型（SPAuditItemType：Document/ListItem/List/Web/Site...）。</summary>
        public string? ItemType { get; set; }
        /// <summary>事件类型（SPAuditEventType：View/Update/Delete/Move/Copy/CheckOut/CheckIn/SecRoleBindUpdate...）。</summary>
        public string EventType { get; set; } = string.Empty;
        public string? EventName { get; set; }
        /// <summary>触发用户的域账号（已由 UserId 解析）。</summary>
        public string? UserLogin { get; set; }
        public DateTime OccurredUtc { get; set; }
        /// <summary>文档/对象的 server-relative URL（DocLocation）。</summary>
        public string? DocLocation { get; set; }
        /// <summary>SP 原始 EventData（XML），保留细节供取证。</summary>
        public string? EventData { get; set; }
        public string? SourceName { get; set; }
        public string? MachineName { get; set; }
    }

    /// <summary>
    /// 把 SPAuditEventType 归并为运维可读的动作类别（设计文档：On-Prem 2019 无独立 Share 事件，
    /// 共享/授权体现为 SecRoleBind*/SecGroupMember* 等权限事件，这里归并解读）。
    /// </summary>
    public static class AuditCategory
    {
        public static string Of(string? eventType)
        {
            var e = (eventType ?? string.Empty);
            switch (e)
            {
                case "View": return "查看";
                case "Update": return "编辑/新建";
                case "Delete":
                case "ChildDelete": return "删除";
                case "Undelete": return "还原";
                case "Move":
                case "ChildMove": return "移动";
                case "Copy": return "复制";
                case "CheckOut": return "签出";
                case "CheckIn": return "签入";
                case "Search": return "搜索";
                case "Workflow": return "工作流";
                case "ProfileChange": return "资料变更";
                case "SchemaChange": return "结构变更";
                case "AuditMaskChange": return "审计设置变更";
                case "SecGroupCreate":
                case "SecGroupDelete":
                case "SecGroupMemberAdd":
                case "SecGroupMemberDel":
                case "SecRoleDefCreate":
                case "SecRoleDefModify":
                case "SecRoleDefDelete":
                case "SecRoleBindUpdate":
                case "SecRoleBindInherit":
                case "SecRoleBindBreakInherit": return "权限/共享变更";
                default: return string.IsNullOrEmpty(e) ? "其它" : e;
            }
        }
    }
}
