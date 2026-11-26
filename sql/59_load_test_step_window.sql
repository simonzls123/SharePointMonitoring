-- 59_load_test_step_window.sql
-- 把压测 SLI 与同期 WFE/SQL 资源样本绑定到明确的 UTC 窗口。
SET XACT_ABORT ON;
GO

IF COL_LENGTH(N'dbo.load_test_step', N'started_utc') IS NULL
    ALTER TABLE dbo.load_test_step ADD started_utc datetime2 NULL;
GO

IF COL_LENGTH(N'dbo.load_test_step', N'finished_utc') IS NULL
    ALTER TABLE dbo.load_test_step ADD finished_utc datetime2 NULL;
GO
