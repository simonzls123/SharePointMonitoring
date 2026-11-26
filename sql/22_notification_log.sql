-- ============================================================
-- 升级脚本：邮件发送记录表 notification_log（幂等）
-- 每封通知邮件逐收件人一行（含失败），用于审计与排查。
-- 由预警/事件/测试发送路径写入；按 sent_at 倒序查询。
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF OBJECT_ID('notification_log', 'U') IS NULL
BEGIN
    CREATE TABLE [notification_log] (
        [id] bigint NOT NULL IDENTITY,
        [sent_at] datetime2 NOT NULL,
        [category] nvarchar(20) NULL,
        [rule_code] nvarchar(50) NULL,
        [level] nvarchar(10) NULL,
        [recipient] nvarchar(200) NULL,
        [subject] nvarchar(300) NULL,
        [object_type] nvarchar(50) NULL,
        [object_name] nvarchar(200) NULL,
        [success] bit NOT NULL,
        [error] nvarchar(500) NULL,
        CONSTRAINT [pk_notification_log] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_notification_log_sent_at] ON [notification_log] ([sent_at] DESC);
END
GO
