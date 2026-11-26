-- ============================================================
-- Upgrade 24: IIS all-request user/client activity aggregation.
-- Supports Top users, WebDAV/automation detection and bulk-use alerts
-- without retaining every normal IIS raw row for long periods.
-- ============================================================

IF OBJECT_ID(N'[iis_user_activity_5min]', N'U') IS NULL
BEGIN
    CREATE TABLE [iis_user_activity_5min]
    (
        [id] bigint IDENTITY(1,1) NOT NULL CONSTRAINT [pk_iis_user_activity_5min] PRIMARY KEY,
        [group_key] nvarchar(64) NOT NULL,
        [bucket_start] datetime2 NOT NULL,
        [environment_id] bigint NULL,
        [server_id] bigint NOT NULL,
        [web_application_id] bigint NULL,
        [site_collection_id] bigint NULL,
        [username] nvarchar(256) NOT NULL,
        [client_ip] nvarchar(100) NOT NULL,
        [client_family] nvarchar(50) NOT NULL,
        [client_confidence] nvarchar(20) NOT NULL,
        [action_group] nvarchar(50) NOT NULL,
        [is_web_dav] bit NOT NULL,
        [is_automation] bit NOT NULL,
        [request_count] bigint NOT NULL,
        [success_count] bigint NOT NULL,
        [failure_count] bigint NOT NULL,
        [error4xx_count] bigint NOT NULL,
        [error5xx_count] bigint NOT NULL,
        [web_dav_operation_count] bigint NOT NULL,
        [write_operation_count] bigint NOT NULL,
        [distinct_uri_count] int NOT NULL,
        [bytes_sent] bigint NOT NULL,
        [bytes_received] bigint NOT NULL,
        [first_seen_utc] datetime2 NOT NULL,
        [last_seen_utc] datetime2 NOT NULL,
        [sample_uri] nvarchar(2000) NULL,
        [sample_user_agent] nvarchar(1000) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_iis_user_activity_5min_group_key' AND [object_id] = OBJECT_ID('iis_user_activity_5min'))
    CREATE UNIQUE INDEX [ix_iis_user_activity_5min_group_key]
        ON [iis_user_activity_5min] ([group_key]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_iis_user_activity_5min_bucket_start_username' AND [object_id] = OBJECT_ID('iis_user_activity_5min'))
    CREATE INDEX [ix_iis_user_activity_5min_bucket_start_username]
        ON [iis_user_activity_5min] ([bucket_start], [username]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_iis_user_activity_5min_bucket_start_client_family_is_web_dav' AND [object_id] = OBJECT_ID('iis_user_activity_5min'))
    CREATE INDEX [ix_iis_user_activity_5min_bucket_start_client_family_is_web_dav]
        ON [iis_user_activity_5min] ([bucket_start], [client_family], [is_web_dav]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_iis_user_activity_5min_bucket_start_site_collection_id' AND [object_id] = OBJECT_ID('iis_user_activity_5min'))
    CREATE INDEX [ix_iis_user_activity_5min_bucket_start_site_collection_id]
        ON [iis_user_activity_5min] ([bucket_start], [site_collection_id]);
GO
