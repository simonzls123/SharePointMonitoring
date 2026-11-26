-- ============================================================
-- Upgrade 32: Agent identity-conflict state (AC-08).
-- Lets the center/Web show ServiceBlocked/IdentityConflict for an
-- Agent whose runtime heartbeat identity was rejected or drifted,
-- while its control core (heartbeat/config/Writer) stays online.
-- Safe to run repeatedly on SQL Server.
-- ============================================================

IF COL_LENGTH('server_node', 'identity_block_reason') IS NULL
    ALTER TABLE [server_node] ADD [identity_block_reason] nvarchar(2000) NULL;
GO
