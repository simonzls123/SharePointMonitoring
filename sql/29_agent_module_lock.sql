-- ============================================================
-- Upgrade 29: agent_module_runtime_status.allow_remote_override
-- AC-04（总 PRD v2 6.3/19）：本地 AllowRemoteOverride=false 的模块，
-- Agent 心跳上报该锁 → Api 对 Web 更新返回 409（LocalLocked），
-- 而不是 200 之后 Agent 侧静默不生效。
-- 幂等可重跑；只增不改。
-- ============================================================
SET XACT_ABORT ON;
GO

IF COL_LENGTH('dbo.agent_module_runtime_status', 'allow_remote_override') IS NULL
    ALTER TABLE [dbo].[agent_module_runtime_status]
        ADD [allow_remote_override] bit NOT NULL CONSTRAINT [df_amrs_allow_remote_override] DEFAULT (1);
GO

PRINT 'Upgrade 29 applied: agent_module_runtime_status.allow_remote_override';
GO
