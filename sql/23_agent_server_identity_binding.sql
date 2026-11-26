-- ============================================================
-- Upgrade 23: bind each Agent token to one authoritative server_node.
-- Prevents a valid token from claiming another AgentId/ServerId and prevents
-- Monitoring.Agent metrics from silently falling back to ServerId=1.
-- ============================================================

IF COL_LENGTH('agent_token', 'server_node_id') IS NULL
    ALTER TABLE [agent_token] ADD [server_node_id] bigint NULL;
GO

-- Existing clean deployments can be backfilled by the already documented AgentId contract.
UPDATE t
SET [server_node_id] = s.[id]
FROM [agent_token] t
JOIN [server_node] s ON s.[agent_id] = t.[agent_id]
WHERE t.[server_node_id] IS NULL;
GO

-- Binding cannot be deterministic while duplicate non-null AgentId values exist.
IF EXISTS (
    SELECT [agent_id]
    FROM [server_node]
    WHERE [agent_id] IS NOT NULL
    GROUP BY [agent_id]
    HAVING COUNT(*) > 1
)
    THROW 51023, 'Duplicate server_node.agent_id values must be resolved before identity binding.', 1;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_server_node_agent_id' AND [object_id] = OBJECT_ID('server_node'))
    CREATE UNIQUE INDEX [ix_server_node_agent_id]
        ON [server_node] ([agent_id]) WHERE [agent_id] IS NOT NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_agent_token_server_node_id' AND [object_id] = OBJECT_ID('agent_token'))
    CREATE INDEX [ix_agent_token_server_node_id] ON [agent_token] ([server_node_id]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name] = 'fk_agent_token_server_node_server_node_id')
    ALTER TABLE [agent_token] WITH CHECK ADD CONSTRAINT [fk_agent_token_server_node_server_node_id]
        FOREIGN KEY ([server_node_id]) REFERENCES [server_node] ([id]);
GO

