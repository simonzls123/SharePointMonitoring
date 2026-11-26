-- ============================================================
-- Upgrade 33: Agent module remote-control state (AC-04).
-- Lets Web show Available / RemoteDisabled / BlockedByLocalPolicy for
-- each module (PRD 6.3: RemoteDisabled and BlockedByLocalPolicy are
-- intentional local policies, NOT Degraded).
-- Safe to run repeatedly on SQL Server.
-- ============================================================

IF COL_LENGTH('agent_module_runtime_status', 'remote_control_state') IS NULL
    ALTER TABLE [agent_module_runtime_status] ADD [remote_control_state] nvarchar(30) NULL;
GO
