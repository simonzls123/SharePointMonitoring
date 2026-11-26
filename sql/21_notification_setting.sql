-- ============================================================
-- 升级脚本：邮件通知设置「DB 覆盖层」表（单行，幂等）
-- 「通知设置」页可在线编辑：SMTP 主机/端口/SSL/账号/密码/发件人/平台URL/收件人列表/启用开关。
-- 覆盖 appsettings 的 Monitoring:Notification 默认；留空字段回退配置。
-- Worker 每轮预警评估实时读取本表，改动即时生效、无需重启。
-- 密码存库（建议配合 DB/磁盘加密），页面只读掩码、不回显。
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF OBJECT_ID('notification_setting', 'U') IS NULL
BEGIN
    CREATE TABLE [notification_setting] (
        [id] bigint NOT NULL IDENTITY,
        [enabled] bit NULL,
        [smtp_host] nvarchar(200) NULL,
        [smtp_port] int NULL,
        [use_ssl] bit NULL,
        [username] nvarchar(200) NULL,
        [password] nvarchar(500) NULL,
        [from_address] nvarchar(200) NULL,
        [from_name] nvarchar(200) NULL,
        [platform_url] nvarchar(500) NULL,
        [recipients_json] nvarchar(max) NULL,
        [updated_by] nvarchar(200) NULL,
        [updated_at] datetime2 NULL,
        CONSTRAINT [pk_notification_setting] PRIMARY KEY ([id])
    );
END
GO
