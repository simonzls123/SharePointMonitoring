-- ============================================================
-- 升级脚本：预警状态机运行时表 + 维护窗口 + 预警时间戳（幂等，可重复执行）
-- 对应实体改动：
--   AlertRuntimeStateEntity（alert_runtime_state，状态机持续时间/静默/恢复确认）
--   MaintenanceWindow（maintenance_window，计划维护静默）
--   AlertEvent.AckedAt / ResolvedAt / ClosedAt（MTTA/MTTR）
-- 用法：在 SharePointMonitoring 库执行本脚本
-- ============================================================

IF OBJECT_ID('alert_runtime_state', 'U') IS NULL
BEGIN
    CREATE TABLE [alert_runtime_state] (
        [id] bigint NOT NULL IDENTITY,
        [rule_id] bigint NOT NULL,
        [object_type] nvarchar(50) NOT NULL,
        [object_id] bigint NULL,
        [consecutive_breach_periods] int NOT NULL DEFAULT 0,
        [consecutive_normal_periods] int NOT NULL DEFAULT 0,
        [active_level] nvarchar(20) NULL,
        [status] nvarchar(30) NOT NULL DEFAULT 'Resolved',
        [first_triggered_at] datetime2 NULL,
        [last_notified_at] datetime2 NULL,
        [last_evaluated_at] datetime2 NULL,
        CONSTRAINT [pk_alert_runtime_state] PRIMARY KEY ([id])
    );
    CREATE UNIQUE INDEX [ix_alert_runtime_state_rule_object]
        ON [alert_runtime_state] ([rule_id], [object_type], [object_id]);
END
GO

IF OBJECT_ID('maintenance_window', 'U') IS NULL
BEGIN
    CREATE TABLE [maintenance_window] (
        [id] bigint NOT NULL IDENTITY,
        [name] nvarchar(200) NOT NULL,
        [scope_object_type] nvarchar(50) NULL,
        [scope_object_id] bigint NULL,
        [start_utc] datetime2 NOT NULL,
        [end_utc] datetime2 NOT NULL,
        [created_by] nvarchar(200) NULL,
        [reason] nvarchar(500) NULL,
        [created_at] datetime2 NOT NULL,
        CONSTRAINT [pk_maintenance_window] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_maintenance_window_time] ON [maintenance_window] ([start_utc], [end_utc]);
END
GO

IF COL_LENGTH('alert_event', 'acked_at') IS NULL
    ALTER TABLE [alert_event] ADD [acked_at] datetime2 NULL;
GO
IF COL_LENGTH('alert_event', 'resolved_at') IS NULL
    ALTER TABLE [alert_event] ADD [resolved_at] datetime2 NULL;
GO
IF COL_LENGTH('alert_event', 'closed_at') IS NULL
    ALTER TABLE [alert_event] ADD [closed_at] datetime2 NULL;
GO
