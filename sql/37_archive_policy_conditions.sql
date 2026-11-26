-- ============================================================
-- 升级脚本 37：归档策略条件补全（PRD v3 R1/R2）
-- 内容：archive_policy 增加 大小上限 / 创建时间 / 访问窗口与次数 / 从未访问 /
--       文档库范围 / 执行窗口 / 占位形态 / 只读在线打开开关
-- 用法：在 SharePointMonitoring 库执行。幂等，可重复执行。
-- ============================================================

IF COL_LENGTH('archive_policy', 'max_file_size_mb') IS NULL
    ALTER TABLE [archive_policy] ADD [max_file_size_mb] int NULL;
GO
IF COL_LENGTH('archive_policy', 'created_days') IS NULL
    ALTER TABLE [archive_policy] ADD [created_days] int NULL;
GO
IF COL_LENGTH('archive_policy', 'access_window_days') IS NULL
    ALTER TABLE [archive_policy] ADD [access_window_days] int NULL;
GO
IF COL_LENGTH('archive_policy', 'max_access_count_in_window') IS NULL
    ALTER TABLE [archive_policy] ADD [max_access_count_in_window] int NULL;
GO
IF COL_LENGTH('archive_policy', 'never_accessed_only') IS NULL
    ALTER TABLE [archive_policy] ADD [never_accessed_only] bit NOT NULL CONSTRAINT [df_archive_policy_never_accessed] DEFAULT (0);
GO
IF COL_LENGTH('archive_policy', 'scope_list_url') IS NULL
    ALTER TABLE [archive_policy] ADD [scope_list_url] nvarchar(1000) NULL;
GO
IF COL_LENGTH('archive_policy', 'schedule_window') IS NULL
    ALTER TABLE [archive_policy] ADD [schedule_window] nvarchar(50) NULL;
GO
IF COL_LENGTH('archive_policy', 'placeholder_mode') IS NULL
    ALTER TABLE [archive_policy] ADD [placeholder_mode] nvarchar(30) NULL CONSTRAINT [df_archive_policy_placeholder] DEFAULT (N'ReadOnlyProxy');
GO
IF COL_LENGTH('archive_policy', 'online_open_enabled') IS NULL
    ALTER TABLE [archive_policy] ADD [online_open_enabled] bit NOT NULL CONSTRAINT [df_archive_policy_online_open] DEFAULT (1);
GO
