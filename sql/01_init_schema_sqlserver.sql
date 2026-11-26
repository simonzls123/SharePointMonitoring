-- ============================================================
-- SharePoint 2019 监测预警与分 Site 部署决策系统
-- SQL Server 初始化脚本（由 EF Core 模型自动生成，请勿手工修改字段）
-- 设计文档：第 9 节数据库设计、29.13 归档表
-- 用法：先 CREATE DATABASE [SharePointMonitoring]，再在该库执行本脚本
-- 注意：iis_request_raw / request_5min_summary / sql_connection_1min 等大表
--       生产环境建议按时间分区并配置清理策略（设计文档 9.4）
-- ============================================================

CREATE TABLE [access_collector_state] (
    [id] bigint NOT NULL IDENTITY,
    [collector_key] nvarchar(400) NOT NULL,
    [collector_id] nvarchar(100) NOT NULL,
    [site_url] nvarchar(500) NULL,
    [source] nvarchar(20) NOT NULL,
    [watermark_utc] datetime2 NULL,
    [trusted_since_utc] datetime2 NULL,
    [last_ok_utc] datetime2 NULL,
    [last_error] nvarchar(1000) NULL,
    CONSTRAINT [pk_access_collector_state] PRIMARY KEY ([id])
);
GO


CREATE TABLE [agent_module_desired_config] (
    [id] bigint NOT NULL IDENTITY,
    [server_node_id] bigint NOT NULL,
    [module_key] nvarchar(50) NOT NULL,
    [remote_override_mode] nvarchar(20) NOT NULL,
    [settings_json] nvarchar(max) NULL,
    [config_version] bigint NOT NULL,
    [updated_by] nvarchar(200) NOT NULL,
    [updated_at] datetime2 NOT NULL,
    [reason] nvarchar(500) NOT NULL,
    CONSTRAINT [pk_agent_module_desired_config] PRIMARY KEY ([id])
);
GO


CREATE TABLE [agent_module_runtime_status] (
    [id] bigint NOT NULL IDENTITY,
    [server_node_id] bigint NOT NULL,
    [module_key] nvarchar(50) NOT NULL,
    [local_enabled] bit NOT NULL,
    [allow_remote_override] bit NOT NULL,
    [remote_override_mode] nvarchar(20) NOT NULL,
    [effective_enabled] bit NOT NULL,
    [config_source] nvarchar(20) NOT NULL,
    [remote_control_state] nvarchar(30) NULL,
    [runtime_state] nvarchar(30) NOT NULL,
    [applied_config_version] bigint NULL,
    [last_attempt_utc] datetime2 NULL,
    [last_success_utc] datetime2 NULL,
    [next_attempt_utc] datetime2 NULL,
    [last_error_code] nvarchar(50) NULL,
    [last_error_message] nvarchar(500) NULL,
    [duration_ms] bigint NULL,
    [row_count] bigint NULL,
    [backlog_bytes] bigint NULL,
    [backlog_records] bigint NULL,
    [cursor_lag_seconds] bigint NULL,
    [consecutive_failures] int NOT NULL,
    [updated_at] datetime2 NOT NULL,
    CONSTRAINT [pk_agent_module_runtime_status] PRIMARY KEY ([id])
);
GO


CREATE TABLE [aggregation_checkpoint] (
    [id] int NOT NULL IDENTITY,
    [last_aggregated_bucket] datetime2 NOT NULL,
    [updated_at] datetime2 NOT NULL,
    CONSTRAINT [pk_aggregation_checkpoint] PRIMARY KEY ([id])
);
GO


CREATE TABLE [alert_event] (
    [id] bigint NOT NULL IDENTITY,
    [rule_id] bigint NOT NULL,
    [alert_level] nvarchar(20) NOT NULL,
    [object_type] nvarchar(50) NULL,
    [object_id] bigint NULL,
    [object_name] nvarchar(500) NULL,
    [current_value] nvarchar(200) NULL,
    [threshold_value] nvarchar(200) NULL,
    [first_triggered_at] datetime2 NOT NULL,
    [last_triggered_at] datetime2 NOT NULL,
    [status] nvarchar(30) NOT NULL,
    [summary] nvarchar(1000) NULL,
    [detail] nvarchar(max) NULL,
    [ack_comment] nvarchar(500) NULL,
    [close_reason] nvarchar(500) NULL,
    [acked_at] datetime2 NULL,
    [resolved_at] datetime2 NULL,
    [closed_at] datetime2 NULL,
    CONSTRAINT [pk_alert_event] PRIMARY KEY ([id])
);
GO


CREATE TABLE [alert_rule] (
    [id] bigint NOT NULL IDENTITY,
    [rule_code] nvarchar(100) NOT NULL,
    [rule_name] nvarchar(200) NOT NULL,
    [scope_type] nvarchar(50) NOT NULL,
    [metric_name] nvarchar(100) NOT NULL,
    [comparison] nvarchar(30) NOT NULL,
    [yellow_threshold] float NULL,
    [red_threshold] float NULL,
    [yellow_condition] nvarchar(max) NULL,
    [red_condition] nvarchar(max) NULL,
    [duration_minutes] int NOT NULL,
    [silence_minutes] int NOT NULL,
    [recovery_periods] int NOT NULL,
    [unit] nvarchar(20) NULL,
    [enabled] bit NOT NULL,
    CONSTRAINT [pk_alert_rule] PRIMARY KEY ([id])
);
GO


CREATE TABLE [alert_runtime_state] (
    [id] bigint NOT NULL IDENTITY,
    [rule_id] bigint NOT NULL,
    [object_type] nvarchar(50) NOT NULL,
    [object_id] bigint NULL,
    [consecutive_breach_periods] int NOT NULL,
    [consecutive_normal_periods] int NOT NULL,
    [active_level] nvarchar(20) NULL,
    [status] nvarchar(30) NOT NULL,
    [first_triggered_at] datetime2 NULL,
    [last_notified_at] datetime2 NULL,
    [last_evaluated_at] datetime2 NULL,
    CONSTRAINT [pk_alert_runtime_state] PRIMARY KEY ([id])
);
GO


CREATE TABLE [app_pool_status] (
    [id] bigint NOT NULL IDENTITY,
    [server_id] bigint NOT NULL,
    [collect_time] datetime2 NOT NULL,
    [name] nvarchar(200) NOT NULL,
    [state] nvarchar(30) NOT NULL,
    [process_id] int NULL,
    [last_recycle_utc] datetime2 NULL,
    [unplanned_recycle_count24h] int NOT NULL,
    CONSTRAINT [pk_app_pool_status] PRIMARY KEY ([id])
);
GO


CREATE TABLE [archive_agent_site] (
    [id] bigint NOT NULL IDENTITY,
    [agent_id] nvarchar(100) NOT NULL,
    [site_url] nvarchar(1000) NOT NULL,
    [machine_name] nvarchar(200) NULL,
    [updated_at] datetime2 NOT NULL,
    CONSTRAINT [pk_archive_agent_site] PRIMARY KEY ([id])
);
GO


CREATE TABLE [archive_agent_worker] (
    [id] bigint NOT NULL IDENTITY,
    [agent_id] nvarchar(100) NOT NULL,
    [site_url] nvarchar(1000) NULL,
    [machine_name] nvarchar(200) NULL,
    [agent_version] nvarchar(50) NULL,
    [worker_slot] int NOT NULL,
    [status] nvarchar(30) NOT NULL,
    [current_job_id] bigint NULL,
    [processed_bytes] bigint NOT NULL,
    [bytes_per_second] bigint NULL,
    [success_count] int NOT NULL,
    [failure_count] int NOT NULL,
    [last_error] nvarchar(2000) NULL,
    [heartbeat_at] datetime2 NULL,
    [lease_expires_at] datetime2 NULL,
    [started_at] datetime2 NULL,
    CONSTRAINT [pk_archive_agent_worker] PRIMARY KEY ([id])
);
GO


CREATE TABLE [archive_content_ref] (
    [sha256] nvarchar(64) NOT NULL,
    [canonical_archive_id] nvarchar(64) NOT NULL,
    [canonical_storage_path] nvarchar(1000) NULL,
    [file_length] bigint NOT NULL,
    [ref_count] int NOT NULL,
    [first_seen_at] datetime2 NOT NULL,
    [last_seen_at] datetime2 NOT NULL,
    CONSTRAINT [pk_archive_content_ref] PRIMARY KEY ([sha256])
);
GO


CREATE TABLE [archive_event] (
    [id] bigint NOT NULL IDENTITY,
    [archive_id] nvarchar(64) NULL,
    [job_id] bigint NULL,
    [event_type] nvarchar(100) NOT NULL,
    [actor] nvarchar(200) NULL,
    [source] nvarchar(100) NULL,
    [message] nvarchar(max) NULL,
    [created_at] datetime2 NOT NULL,
    CONSTRAINT [pk_archive_event] PRIMARY KEY ([id])
);
GO


CREATE TABLE [archive_item] (
    [archive_id] nvarchar(64) NOT NULL,
    [policy_id] bigint NULL,
    [farm_id] nvarchar(100) NULL,
    [site_url] nvarchar(500) NULL,
    [web_id] uniqueidentifier NULL,
    [list_id] uniqueidentifier NULL,
    [item_id] int NULL,
    [file_unique_id] uniqueidentifier NULL,
    [original_url] nvarchar(1000) NULL,
    [file_name] nvarchar(260) NULL,
    [file_length] bigint NOT NULL,
    [sha256] nvarchar(64) NULL,
    [content_type] nvarchar(200) NULL,
    [author] nvarchar(200) NULL,
    [editor] nvarchar(200) NULL,
    [created_time] datetime2 NULL,
    [modified_time] datetime2 NULL,
    [storage_path] nvarchar(1000) NULL,
    [manifest_path] nvarchar(1000) NULL,
    [shortcut_url] nvarchar(1000) NULL,
    [status] nvarchar(50) NOT NULL,
    [archived_at] datetime2 NULL,
    [restored_at] datetime2 NULL,
    [expire_at] datetime2 NULL,
    [legal_hold_until] datetime2 NULL,
    [is_deduplicated] bit NOT NULL,
    [url_hash] varbinary(16) NULL,
    CONSTRAINT [pk_archive_item] PRIMARY KEY ([archive_id])
);
GO


CREATE TABLE [archive_job] (
    [id] bigint NOT NULL IDENTITY,
    [job_type] nvarchar(50) NOT NULL,
    [archive_id] nvarchar(64) NULL,
    [status] nvarchar(50) NOT NULL,
    [priority] int NOT NULL,
    [lease_owner] nvarchar(200) NULL,
    [lease_until] datetime2 NULL,
    [retry_count] int NOT NULL,
    [max_retry] int NOT NULL,
    [requested_by] nvarchar(200) NULL,
    [requested_at] datetime2 NOT NULL,
    [started_at] datetime2 NULL,
    [finished_at] datetime2 NULL,
    [error_code] nvarchar(100) NULL,
    [error_message] nvarchar(max) NULL,
    [target_override_path] nvarchar(500) NULL,
    [bytes_processed] bigint NOT NULL,
    [progress_note] nvarchar(500) NULL,
    [last_progress_at] datetime2 NULL,
    [site_url] nvarchar(1000) NULL,
    [bytes_per_second] bigint NULL,
    [claim_version] int NOT NULL,
    CONSTRAINT [pk_archive_job] PRIMARY KEY ([id])
);
GO


CREATE TABLE [archive_open_audit] (
    [id] bigint NOT NULL IDENTITY,
    [archive_id] nvarchar(64) NOT NULL,
    [actor] nvarchar(200) NULL,
    [client_ip] nvarchar(64) NULL,
    [method] nvarchar(20) NOT NULL,
    [result] nvarchar(30) NOT NULL,
    [user_agent] nvarchar(500) NULL,
    [occurred_utc] datetime2 NOT NULL,
    CONSTRAINT [pk_archive_open_audit] PRIMARY KEY ([id])
);
GO


CREATE TABLE [archive_policy] (
    [id] bigint NOT NULL IDENTITY,
    [name] nvarchar(200) NOT NULL,
    [scope_site_url] nvarchar(500) NULL,
    [scope_list_id] uniqueidentifier NULL,
    [folder_path] nvarchar(1000) NULL,
    [last_modified_days] int NULL,
    [last_access_days] int NULL,
    [min_file_size_mb] int NULL,
    [max_file_size_mb] int NULL,
    [created_days] int NULL,
    [access_window_days] int NULL,
    [max_access_count_in_window] int NULL,
    [never_accessed_only] bit NOT NULL,
    [scope_list_url] nvarchar(1000) NULL,
    [schedule_window] nvarchar(50) NULL,
    [placeholder_mode] nvarchar(30) NULL,
    [online_open_enabled] bit NOT NULL,
    [include_extensions] nvarchar(max) NULL,
    [exclude_paths] nvarchar(max) NULL,
    [require_approval] bit NOT NULL,
    [auto_archive] bit NOT NULL,
    [enabled] bit NOT NULL,
    [created_by] nvarchar(200) NULL,
    [created_at] datetime2 NOT NULL,
    [updated_at] datetime2 NOT NULL,
    [retention_days] int NULL,
    [disposition_action] nvarchar(30) NULL,
    CONSTRAINT [pk_archive_policy] PRIMARY KEY ([id])
);
GO


CREATE TABLE [archive_scan_item] (
    [id] bigint NOT NULL IDENTITY,
    [run_id] uniqueidentifier NOT NULL,
    [policy_id] bigint NOT NULL,
    [site_url] nvarchar(500) NOT NULL,
    [web_id] uniqueidentifier NULL,
    [list_id] uniqueidentifier NULL,
    [dir_name] nvarchar(2000) NULL,
    [leaf_name] nvarchar(260) NOT NULL,
    [full_url_norm] nvarchar(2000) NOT NULL,
    [file_length] bigint NOT NULL,
    [modified_utc] datetime2 NULL,
    [created_utc] datetime2 NULL,
    [hit_reason] nvarchar(500) NULL,
    [review_status] nvarchar(30) NOT NULL,
    [review_error] nvarchar(500) NULL,
    [created_at] datetime2 NOT NULL,
    CONSTRAINT [pk_archive_scan_item] PRIMARY KEY ([id])
);
GO


CREATE TABLE [archive_scan_state] (
    [policy_id] bigint NOT NULL,
    [site_url] nvarchar(500) NOT NULL,
    [scan_status] nvarchar(30) NOT NULL,
    [watermark_utc] datetime2 NULL,
    [next_page_token] nvarchar(200) NULL,
    [last_scan_started_utc] datetime2 NULL,
    [last_scan_completed_utc] datetime2 NULL,
    [items_scanned_total] bigint NOT NULL,
    [items_queued_total] bigint NOT NULL,
    [last_error] nvarchar(2000) NULL,
    CONSTRAINT [pk_archive_scan_state] PRIMARY KEY ([policy_id])
);
GO


CREATE TABLE [archive_site_tree] (
    [id] bigint NOT NULL IDENTITY,
    [agent_id] nvarchar(100) NULL,
    [site_url] nvarchar(1000) NOT NULL,
    [site_path] nvarchar(1000) NULL,
    [path] nvarchar(1000) NOT NULL,
    [parent_path] nvarchar(1000) NULL,
    [name] nvarchar(260) NOT NULL,
    [depth] int NOT NULL,
    [file_count] int NOT NULL,
    [updated_at] datetime2 NOT NULL,
    CONSTRAINT [pk_archive_site_tree] PRIMARY KEY ([id])
);
GO


CREATE TABLE [archive_storage_setting] (
    [id] bigint NOT NULL IDENTITY,
    [backend] nvarchar(30) NULL,
    [storage_root] nvarchar(500) NULL,
    [azure_container] nvarchar(200) NULL,
    [restore_url_base] nvarchar(500) NULL,
    [open_url_base] nvarchar(500) NULL,
    [updated_by] nvarchar(200) NULL,
    [updated_at] datetime2 NOT NULL,
    CONSTRAINT [pk_archive_storage_setting] PRIMARY KEY ([id])
);
GO


CREATE TABLE [audit_log] (
    [id] bigint NOT NULL IDENTITY,
    [actor] nvarchar(200) NOT NULL,
    [action] nvarchar(100) NOT NULL,
    [object_type] nvarchar(50) NULL,
    [object_id] nvarchar(100) NULL,
    [detail] nvarchar(max) NULL,
    [created_at] datetime2 NOT NULL,
    CONSTRAINT [pk_audit_log] PRIMARY KEY ([id])
);
GO


CREATE TABLE [availability_probe_result] (
    [id] bigint NOT NULL IDENTITY,
    [target_id] bigint NOT NULL,
    [started_utc] datetime2 NOT NULL,
    [completed_utc] datetime2 NOT NULL,
    [success] bit NOT NULL,
    [status_code] int NULL,
    [dns_ms] int NULL,
    [connect_ms] int NULL,
    [tls_ms] int NULL,
    [ttfb_ms] int NULL,
    [download_ms] int NULL,
    [total_ms] int NOT NULL,
    [bytes_read] int NOT NULL,
    [error_code] nvarchar(100) NULL,
    [error_message] nvarchar(2000) NULL,
    [server_header] nvarchar(200) NULL,
    CONSTRAINT [pk_availability_probe_result] PRIMARY KEY ([id])
);
GO


CREATE TABLE [availability_probe_target] (
    [id] bigint NOT NULL IDENTITY,
    [name] nvarchar(200) NOT NULL,
    [url] nvarchar(1000) NOT NULL,
    [probe_kind] nvarchar(30) NOT NULL,
    [expected_status_min] int NOT NULL,
    [expected_status_max] int NOT NULL,
    [timeout_seconds] int NOT NULL,
    [interval_minutes] int NOT NULL,
    [enabled] bit NOT NULL,
    [created_utc] datetime2 NOT NULL,
    [updated_utc] datetime2 NOT NULL,
    [notes] nvarchar(500) NULL,
    CONSTRAINT [pk_availability_probe_target] PRIMARY KEY ([id])
);
GO


CREATE TABLE [capacity_change_event] (
    [id] bigint NOT NULL IDENTITY,
    [occurred_utc] datetime2 NOT NULL,
    [change_type] nvarchar(30) NOT NULL,
    [title] nvarchar(200) NOT NULL,
    [description] nvarchar(max) NULL,
    [owner] nvarchar(100) NULL,
    [external_id] nvarchar(200) NULL,
    [source] nvarchar(30) NOT NULL,
    [affected_servers] nvarchar(500) NULL,
    [environment_id] bigint NULL,
    [created_utc] datetime2 NOT NULL,
    CONSTRAINT [pk_capacity_change_event] PRIMARY KEY ([id])
);
GO


CREATE TABLE [capacity_hourly] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [server_id] bigint NOT NULL,
    [active_user_count] int NOT NULL,
    [peak_active_users_5m] int NOT NULL,
    [request_count] bigint NOT NULL,
    [dynamic_request_count] bigint NOT NULL,
    [peak_rps] decimal(18,3) NOT NULL,
    [average_rps] decimal(18,3) NOT NULL,
    [p95_ms] int NOT NULL,
    [p99_ms] int NOT NULL,
    [p50_ms] int NOT NULL,
    [p75_ms] int NOT NULL,
    [slow1s_count] bigint NOT NULL,
    [slow3s_count] bigint NOT NULL,
    [slow5s_count] bigint NOT NULL,
    [static_request_count] bigint NOT NULL,
    [auth401_count] bigint NOT NULL,
    [file_size_small_count] bigint NOT NULL,
    [file_size_1_10mb_count] bigint NOT NULL,
    [file_size_10_100mb_count] bigint NOT NULL,
    [file_size_over_100mb_count] bigint NOT NULL,
    [error4xx_count] bigint NOT NULL,
    [error5xx_count] bigint NOT NULL,
    [status503count] bigint NOT NULL,
    [bytes_sent] bigint NOT NULL,
    [bytes_received] bigint NOT NULL,
    [webdav_operation_count] bigint NOT NULL,
    [automation_request_count] bigint NOT NULL,
    CONSTRAINT [pk_capacity_hourly] PRIMARY KEY ([id])
);
GO


CREATE TABLE [client_latency_observation] (
    [id] bigint NOT NULL IDENTITY,
    [target_url] nvarchar(1000) NOT NULL,
    [page_name] nvarchar(200) NULL,
    [recorded_at_utc] datetime2 NOT NULL,
    [browser] nvarchar(100) NULL,
    [device_type] nvarchar(50) NULL,
    [dns_ms] int NULL,
    [ttfb_ms] int NULL,
    [download_ms] int NULL,
    [dom_content_loaded_ms] int NULL,
    [load_ms] int NULL,
    [stable_ms] int NULL,
    [status_code] int NULL,
    [success] bit NOT NULL,
    [client_user] nvarchar(100) NULL,
    [user_agent] nvarchar(1000) NULL,
    [error_message] nvarchar(2000) NULL,
    CONSTRAINT [pk_client_latency_observation] PRIMARY KEY ([id])
);
GO


CREATE TABLE [content_database] (
    [id] bigint NOT NULL IDENTITY,
    [environment_id] bigint NOT NULL,
    [sp_id] uniqueidentifier NULL,
    [db_name] nvarchar(200) NOT NULL,
    [sql_server] nvarchar(200) NULL,
    [web_application_id] bigint NULL,
    [status] nvarchar(50) NULL,
    CONSTRAINT [pk_content_database] PRIMARY KEY ([id])
);
GO


CREATE TABLE [content_db_daily_snapshot] (
    [id] bigint NOT NULL IDENTITY,
    [snapshot_date] datetime2 NOT NULL,
    [content_database_id] bigint NOT NULL,
    [data_size_bytes] bigint NOT NULL,
    [log_size_bytes] bigint NOT NULL,
    [site_count] int NOT NULL,
    [largest_site_id] bigint NULL,
    [largest_site_ratio] decimal(10,4) NOT NULL,
    [growth30d_bytes] bigint NOT NULL,
    [projected90d_bytes] bigint NOT NULL,
    [backup_duration_min] int NULL,
    [risk_level] nvarchar(30) NOT NULL,
    [days_to_red_threshold] int NULL,
    CONSTRAINT [pk_content_db_daily_snapshot] PRIMARY KEY ([id])
);
GO


CREATE TABLE [dirty_aggregation_window] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [marked_at] datetime2 NOT NULL,
    [processed] bit NOT NULL,
    CONSTRAINT [pk_dirty_aggregation_window] PRIMARY KEY ([id])
);
GO


CREATE TABLE [doc_access_summary] (
    [id] bigint NOT NULL IDENTITY,
    [site_url] nvarchar(500) NOT NULL,
    [doc_url_norm] nvarchar(2000) NOT NULL,
    [last_access_utc] datetime2 NULL,
    [last_view_utc] datetime2 NULL,
    [last_write_utc] datetime2 NULL,
    [access_count_30d] int NOT NULL,
    [access_count_180d] int NOT NULL,
    [access_count_365d] int NOT NULL,
    [sources] nvarchar(50) NULL,
    [updated_at] datetime2 NOT NULL,
    CONSTRAINT [pk_doc_access_summary] PRIMARY KEY ([id])
);
GO


CREATE TABLE [environment] (
    [id] bigint NOT NULL IDENTITY,
    [name] nvarchar(100) NOT NULL,
    [code] nvarchar(50) NOT NULL,
    [description] nvarchar(500) NULL,
    [is_active] bit NOT NULL,
    CONSTRAINT [pk_environment] PRIMARY KEY ([id])
);
GO


CREATE TABLE [event_log_raw] (
    [id] bigint NOT NULL IDENTITY,
    [server_id] bigint NOT NULL,
    [time_created] datetime2 NOT NULL,
    [log_name] nvarchar(100) NOT NULL,
    [event_id] int NOT NULL,
    [provider] nvarchar(200) NULL,
    [level] tinyint NOT NULL,
    [machine_name] nvarchar(200) NULL,
    [message] nvarchar(max) NULL,
    [correlation_activity_id] nvarchar(64) NULL,
    [line_key] nvarchar(200) NOT NULL,
    CONSTRAINT [pk_event_log_raw] PRIMARY KEY ([id])
);
GO


CREATE TABLE [iis_request_raw] (
    [id] bigint NOT NULL IDENTITY,
    [server_id] bigint NOT NULL,
    [request_time] datetime2 NOT NULL,
    [cs_host] nvarchar(200) NULL,
    [cs_method] nvarchar(20) NULL,
    [uri_stem] nvarchar(2000) NOT NULL,
    [uri_query] nvarchar(2000) NULL,
    [username] nvarchar(256) NULL,
    [client_ip] nvarchar(100) NULL,
    [user_agent] nvarchar(1000) NULL,
    [referer] nvarchar(2000) NULL,
    [action] nvarchar(30) NULL,
    [status_code] int NOT NULL,
    [sub_status] int NOT NULL,
    [win32status] bigint NOT NULL,
    [bytes_sent] bigint NOT NULL,
    [bytes_received] bigint NOT NULL,
    [time_taken_ms] int NOT NULL,
    [request_type] nvarchar(50) NULL,
    [site_collection_id] bigint NULL,
    [line_key] nvarchar(200) NOT NULL,
    [is_anomaly] bit NOT NULL,
    CONSTRAINT [pk_iis_request_raw] PRIMARY KEY ([id])
);
GO


CREATE TABLE [iis_user_activity_5min] (
    [id] bigint NOT NULL IDENTITY,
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
    [sample_user_agent] nvarchar(1000) NULL,
    CONSTRAINT [pk_iis_user_activity_5min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [ingest_batch] (
    [id] bigint NOT NULL IDENTITY,
    [batch_id] nvarchar(100) NOT NULL,
    [agent_id] nvarchar(100) NULL,
    [received_at] datetime2 NOT NULL,
    [record_count] int NOT NULL,
    CONSTRAINT [pk_ingest_batch] PRIMARY KEY ([id])
);
GO


CREATE TABLE [load_test_run] (
    [id] bigint NOT NULL IDENTITY,
    [name] nvarchar(200) NOT NULL,
    [target_url] nvarchar(1000) NOT NULL,
    [scenario_json] nvarchar(max) NULL,
    [target_concurrent_users] int NOT NULL,
    [status] nvarchar(30) NOT NULL,
    [started_utc] datetime2 NULL,
    [finished_utc] datetime2 NULL,
    [created_by] nvarchar(100) NULL,
    [notes] nvarchar(max) NULL,
    [tested_version] nvarchar(100) NULL,
    [site_url] nvarchar(1000) NULL,
    [content_library] nvarchar(500) NULL,
    [bottleneck] nvarchar(200) NULL,
    [conclusion] nvarchar(max) NULL,
    CONSTRAINT [pk_load_test_run] PRIMARY KEY ([id])
);
GO


CREATE TABLE [load_test_step] (
    [id] bigint NOT NULL IDENTITY,
    [run_id] bigint NOT NULL,
    [percent_of_target] int NOT NULL,
    [concurrency] int NOT NULL,
    [duration_seconds] int NOT NULL,
    [started_utc] datetime2 NULL,
    [finished_utc] datetime2 NULL,
    [request_count] bigint NOT NULL,
    [error_count] bigint NOT NULL,
    [rps_avg] decimal(18,3) NOT NULL,
    [p50_ms] int NOT NULL,
    [p75_ms] int NOT NULL,
    [p95_ms] int NOT NULL,
    [p99_ms] int NOT NULL,
    [wfe_cpu_p95] decimal(10,2) NULL,
    [sql_cpu_p95] decimal(10,2) NULL,
    [status] nvarchar(30) NOT NULL,
    [notes] nvarchar(max) NULL,
    CONSTRAINT [pk_load_test_step] PRIMARY KEY ([id])
);
GO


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
GO


CREATE TABLE [metric_baseline] (
    [id] bigint NOT NULL IDENTITY,
    [calculated_at] datetime2 NOT NULL,
    [metric_name] nvarchar(100) NOT NULL,
    [scope] nvarchar(200) NOT NULL,
    [day_of_week] int NOT NULL,
    [hour] int NOT NULL,
    [median] decimal(18,4) NOT NULL,
    [p95] decimal(18,4) NOT NULL,
    [sample_count] int NOT NULL,
    CONSTRAINT [pk_metric_baseline] PRIMARY KEY ([id])
);
GO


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
GO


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
GO


CREATE TABLE [process_activity_history] (
    [server_id] bigint NOT NULL,
    [bucket_utc] datetime2 NOT NULL,
    [observed_utc] datetime2 NOT NULL,
    [payload] nvarchar(max) NOT NULL,
    CONSTRAINT [pk_process_activity_history] PRIMARY KEY ([server_id], [bucket_utc])
);
GO


CREATE TABLE [process_activity_latest] (
    [server_id] bigint NOT NULL,
    [observed_utc] datetime2 NOT NULL,
    [received_utc] datetime2 NOT NULL,
    [instance_id] nvarchar(32) NOT NULL,
    [sequence] bigint NOT NULL,
    [payload] nvarchar(max) NOT NULL,
    CONSTRAINT [pk_process_activity_latest] PRIMARY KEY ([server_id])
);
GO


CREATE TABLE [process_activity_request] (
    [id] uniqueidentifier NOT NULL,
    [server_id] bigint NOT NULL,
    [process_id] int NOT NULL,
    [start_utc_ticks] bigint NOT NULL,
    [mode] nvarchar(10) NOT NULL,
    [status] nvarchar(20) NOT NULL,
    [created_utc] datetime2 NOT NULL,
    [expires_utc] datetime2 NOT NULL,
    [requested_by] nvarchar(256) NOT NULL,
    [lease_id] uniqueidentifier NULL,
    [claimed_utc] datetime2 NULL,
    [completed_utc] datetime2 NULL,
    [session_id] uniqueidentifier NULL,
    CONSTRAINT [pk_process_activity_request] PRIMARY KEY ([id])
);
GO


CREATE TABLE [process_activity_result] (
    [session_id] uniqueidentifier NOT NULL,
    [server_id] bigint NOT NULL,
    [process_id] int NOT NULL,
    [start_utc_ticks] bigint NOT NULL,
    [mode] nvarchar(10) NOT NULL,
    [started_utc] datetime2 NOT NULL,
    [completed_utc] datetime2 NOT NULL,
    [received_utc] datetime2 NOT NULL,
    [request_id] uniqueidentifier NULL,
    [status] nvarchar(80) NOT NULL,
    [payload] nvarchar(max) NOT NULL,
    CONSTRAINT [pk_process_activity_result] PRIMARY KEY ([session_id])
);
GO


CREATE TABLE [process_forensics_snapshot] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [server_id] bigint NOT NULL,
    [host_cpu_percent] decimal(10,2) NULL,
    [trigger_reason] nvarchar(300) NOT NULL,
    [process_count] int NOT NULL,
    [processes_json] nvarchar(max) NOT NULL,
    [primary_process_id] int NULL,
    [primary_process_name] nvarchar(300) NULL,
    [primary_executable_path] nvarchar(2000) NULL,
    [primary_command_line] nvarchar(max) NULL,
    [primary_cpu_percent] decimal(10,2) NULL,
    [primary_private_bytes] bigint NULL,
    [primary_thread_count] int NULL,
    [primary_start_utc] datetime2 NULL,
    [primary_parent_process_id] int NULL,
    [dump_path] nvarchar(2000) NULL,
    [dump_bytes] bigint NULL,
    [dump_status] nvarchar(100) NULL,
    CONSTRAINT [pk_process_forensics_snapshot] PRIMARY KEY ([id])
);
GO


CREATE TABLE [request_5min_summary] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [environment_id] bigint NULL,
    [server_id] bigint NOT NULL,
    [web_application_id] bigint NULL,
    [site_collection_id] bigint NULL,
    [request_type] nvarchar(50) NOT NULL,
    [request_count] bigint NOT NULL,
    [error4xx_count] bigint NOT NULL,
    [error5xx_count] bigint NOT NULL,
    [status503count] bigint NOT NULL,
    [avg_ms] decimal(10,2) NOT NULL,
    [p95ms] int NOT NULL,
    [p99ms] int NOT NULL,
    [max_ms] int NOT NULL,
    [bytes_sent] bigint NOT NULL,
    [unique_user_count] int NOT NULL,
    [percentile_quality] nvarchar(20) NOT NULL,
    CONSTRAINT [pk_request_5min_summary] PRIMARY KEY ([id])
);
GO


CREATE TABLE [request_daily_summary] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [environment_id] bigint NULL,
    [server_id] bigint NOT NULL,
    [web_application_id] bigint NULL,
    [site_collection_id] bigint NULL,
    [request_type] nvarchar(50) NOT NULL,
    [request_count] bigint NOT NULL,
    [error4xx_count] bigint NOT NULL,
    [error5xx_count] bigint NOT NULL,
    [status503count] bigint NOT NULL,
    [avg_ms] decimal(10,2) NOT NULL,
    [p95ms] int NOT NULL,
    [p99ms] int NOT NULL,
    [max_ms] int NOT NULL,
    [bytes_sent] bigint NOT NULL,
    [unique_user_count] int NOT NULL,
    [percentile_quality] nvarchar(20) NOT NULL,
    CONSTRAINT [pk_request_daily_summary] PRIMARY KEY ([id])
);
GO


CREATE TABLE [request_hourly_summary] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [environment_id] bigint NULL,
    [server_id] bigint NOT NULL,
    [web_application_id] bigint NULL,
    [site_collection_id] bigint NULL,
    [request_type] nvarchar(50) NOT NULL,
    [request_count] bigint NOT NULL,
    [error4xx_count] bigint NOT NULL,
    [error5xx_count] bigint NOT NULL,
    [status503count] bigint NOT NULL,
    [avg_ms] decimal(10,2) NOT NULL,
    [p95ms] int NOT NULL,
    [p99ms] int NOT NULL,
    [max_ms] int NOT NULL,
    [bytes_sent] bigint NOT NULL,
    [unique_user_count] int NOT NULL,
    [percentile_quality] nvarchar(20) NOT NULL,
    CONSTRAINT [pk_request_hourly_summary] PRIMARY KEY ([id])
);
GO


CREATE TABLE [request_quality_5min] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [server_id] bigint NOT NULL,
    [web_application_id] bigint NULL,
    [site_collection_id] bigint NULL,
    [request_type] nvarchar(50) NOT NULL,
    [request_count] bigint NOT NULL,
    [dynamic_request_count] bigint NOT NULL,
    [static_request_count] bigint NOT NULL,
    [auth401_count] bigint NOT NULL,
    [avg_ms] decimal(10,2) NOT NULL,
    [p50_ms] int NOT NULL,
    [p75_ms] int NOT NULL,
    [p95_ms] int NOT NULL,
    [p99_ms] int NOT NULL,
    [max_ms] int NOT NULL,
    [slow1s_count] bigint NOT NULL,
    [slow3s_count] bigint NOT NULL,
    [slow5s_count] bigint NOT NULL,
    [file_size_small_count] bigint NOT NULL,
    [file_size_1_10mb_count] bigint NOT NULL,
    [file_size_10_100mb_count] bigint NOT NULL,
    [file_size_over_100mb_count] bigint NOT NULL,
    [percentile_quality] nvarchar(20) NOT NULL,
    CONSTRAINT [pk_request_quality_5min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [server_node] (
    [id] bigint NOT NULL IDENTITY,
    [environment_id] bigint NOT NULL,
    [server_name] nvarchar(100) NOT NULL,
    [server_role] nvarchar(50) NOT NULL,
    [ip_address] nvarchar(50) NULL,
    [agent_id] nvarchar(100) NULL,
    [agent_version] nvarchar(50) NULL,
    [machine_name] nvarchar(200) NULL,
    [agent_role] nvarchar(50) NULL,
    [site_url] nvarchar(1000) NULL,
    [last_heartbeat] datetime2 NULL,
    [status] nvarchar(30) NOT NULL,
    [agent_cpu_percent] float NULL,
    [agent_private_memory_mb] bigint NULL,
    [agent_resource_limited] bit NULL,
    [iis_unread_bytes] bigint NULL,
    [uls_unread_bytes] bigint NULL,
    [iis_cursor_lag_seconds] int NULL,
    [uls_cursor_lag_seconds] int NULL,
    [spool_bytes] bigint NULL,
    [spool_batch_count] int NULL,
    [iis_lines_processed] bigint NULL,
    [iis_bytes_processed] bigint NULL,
    [uls_lines_processed] bigint NULL,
    [uls_bytes_processed] bigint NULL,
    [identity_block_reason] nvarchar(2000) NULL,
    [desired_config_version] bigint NOT NULL,
    [applied_config_version] bigint NULL,
    [last_config_updated_at] datetime2 NULL,
    [last_config_applied_at] datetime2 NULL,
    CONSTRAINT [pk_server_node] PRIMARY KEY ([id])
);
GO


CREATE TABLE [server_perf_1min] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [server_id] bigint NOT NULL,
    [cpu_percent] decimal(10,2) NOT NULL,
    [processor_queue_length] decimal(10,2) NOT NULL,
    [memory_available_mb] bigint NOT NULL,
    [memory_available_percent] decimal(10,2) NOT NULL,
    [disk_free_percent_min] decimal(10,2) NOT NULL,
    [iis_current_connections] int NOT NULL,
    [aspnet_requests_queued] int NOT NULL,
    [aspnet_request_wait_time_ms] int NOT NULL,
    CONSTRAINT [pk_server_perf_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [server_perf_detail_1min] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [server_id] bigint NOT NULL,
    [disk_read_latency_ms] decimal(10,2) NULL,
    [disk_write_latency_ms] decimal(10,2) NULL,
    [disk_read_iops] decimal(10,2) NULL,
    [disk_write_iops] decimal(10,2) NULL,
    [disk_queue_length] decimal(10,2) NULL,
    [nic_rx_bytes_per_sec] decimal(18,2) NULL,
    [nic_tx_bytes_per_sec] decimal(18,2) NULL,
    [nic_utilization_percent] decimal(10,2) NULL,
    [aspnet_requests_per_sec] decimal(10,2) NULL,
    [aspnet_requests_executing] decimal(10,2) NULL,
    [aspnet_requests_rejected_delta] bigint NULL,
    [gc_time_percent] decimal(10,2) NULL,
    [pages_per_sec] decimal(10,2) NULL,
    [page_faults_per_sec] decimal(10,2) NULL,
    [disk_volumes_json] nvarchar(max) NULL,
    [top_processes_json] nvarchar(max) NULL,
    CONSTRAINT [pk_server_perf_detail_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [server_perf_hourly] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [server_id] bigint NOT NULL,
    [sample_count] int NOT NULL,
    [cpu_avg] decimal(10,2) NOT NULL,
    [cpu_p95] decimal(10,2) NOT NULL,
    [cpu_max] decimal(10,2) NOT NULL,
    [processor_queue_avg] decimal(10,2) NOT NULL,
    [processor_queue_p95] decimal(10,2) NOT NULL,
    [memory_available_min_mb] bigint NOT NULL,
    [memory_available_avg_percent] decimal(10,2) NOT NULL,
    [disk_free_min_percent] decimal(10,2) NOT NULL,
    [iis_connections_avg] int NOT NULL,
    [iis_connections_peak] int NOT NULL,
    [aspnet_requests_queued_p95] int NOT NULL,
    [aspnet_request_wait_ms_p95] int NOT NULL,
    [disk_read_latency_ms_p95] decimal(10,2) NULL,
    [disk_write_latency_ms_p95] decimal(10,2) NULL,
    [disk_read_iops_avg] decimal(10,2) NULL,
    [disk_write_iops_avg] decimal(10,2) NULL,
    [nic_utilization_percent_p95] decimal(10,2) NULL,
    [aspnet_requests_per_sec_avg] decimal(10,2) NULL,
    [aspnet_requests_executing_p95] decimal(10,2) NULL,
    [aspnet_requests_rejected_total] bigint NULL,
    [gc_time_percent_p95] decimal(10,2) NULL,
    [pages_per_sec_avg] decimal(10,2) NULL,
    [w3wp_cpu_percent_p95] decimal(10,2) NULL,
    [w3wp_private_bytes_max] bigint NULL,
    [w3wp_threads_max] int NULL,
    CONSTRAINT [pk_server_perf_hourly] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sharepoint_health_finding] (
    [id] bigint NOT NULL IDENTITY,
    [snapshot_id] bigint NOT NULL,
    [title] nvarchar(500) NOT NULL,
    [severity] nvarchar(50) NULL,
    [category] nvarchar(200) NULL,
    [explanation] nvarchar(max) NULL,
    [remedy] nvarchar(max) NULL,
    [report_status] nvarchar(50) NULL,
    [source_url] nvarchar(1000) NULL,
    CONSTRAINT [pk_sharepoint_health_finding] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sharepoint_health_hourly] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [server_id] bigint NOT NULL,
    [health_analyzer_critical_count] int NOT NULL,
    [health_analyzer_warning_count] int NOT NULL,
    [timer_job_failure_count] int NOT NULL,
    [search_error_count] int NOT NULL,
    [uls_unexpected_count] int NOT NULL,
    [app_pool_unplanned_recycle_count] int NOT NULL,
    [wfe_service_healthy] bit NULL,
    [search_service_healthy] bit NULL,
    [distributed_cache_healthy] bit NULL,
    [search_crawl_status] nvarchar(30) NULL,
    [search_crawl_duration_minutes] int NULL,
    [search_query_error_count] int NULL,
    [search_crawl_error_count] int NULL,
    [office_online_healthy] bit NULL,
    [status] nvarchar(20) NOT NULL,
    [reason] nvarchar(500) NULL,
    CONSTRAINT [pk_sharepoint_health_hourly] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sharepoint_health_snapshot] (
    [id] bigint NOT NULL IDENTITY,
    [collector_id] nvarchar(100) NOT NULL,
    [machine_name] nvarchar(200) NOT NULL,
    [farm_id] nvarchar(100) NULL,
    [server_node_id] bigint NULL,
    [collected_at_utc] datetime2 NOT NULL,
    [health_analyzer_critical_count] int NULL,
    [health_analyzer_warning_count] int NULL,
    [health_analyzer_success_count] int NULL,
    [timer_job_failure_count] int NULL,
    [timer_job_succeeded_count] int NULL,
    [timer_job_history_count] int NULL,
    [wfe_service_healthy] bit NULL,
    [search_service_healthy] bit NULL,
    [distributed_cache_healthy] bit NULL,
    [search_crawl_status] nvarchar(30) NULL,
    [search_crawl_duration_minutes] int NULL,
    [search_query_error_count] int NULL,
    [search_crawl_error_count] int NULL,
    [office_online_healthy] bit NULL,
    [office_online_status] nvarchar(200) NULL,
    [search_service_status] nvarchar(30) NULL,
    [distributed_cache_status] nvarchar(30) NULL,
    [reasons] nvarchar(2000) NULL,
    CONSTRAINT [pk_sharepoint_health_snapshot] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sharepoint_service_status] (
    [id] bigint NOT NULL IDENTITY,
    [snapshot_id] bigint NOT NULL,
    [service_name] nvarchar(300) NOT NULL,
    [service_type] nvarchar(300) NULL,
    [status] nvarchar(50) NULL,
    [healthy] bit NULL,
    CONSTRAINT [pk_sharepoint_service_status] PRIMARY KEY ([id])
);
GO


CREATE TABLE [site_collection] (
    [id] bigint NOT NULL IDENTITY,
    [environment_id] bigint NOT NULL,
    [sp_id] uniqueidentifier NULL,
    [url] nvarchar(1000) NOT NULL,
    [host] nvarchar(200) NULL,
    [path] nvarchar(800) NOT NULL,
    [web_application_id] bigint NULL,
    [content_database_id] bigint NULL,
    [owner] nvarchar(200) NULL,
    [secondary_owner] nvarchar(200) NULL,
    [lock_state] nvarchar(50) NULL,
    [is_active] bit NOT NULL,
    CONSTRAINT [pk_site_collection] PRIMARY KEY ([id])
);
GO


CREATE TABLE [site_daily_snapshot] (
    [id] bigint NOT NULL IDENTITY,
    [snapshot_date] datetime2 NOT NULL,
    [site_collection_id] bigint NOT NULL,
    [content_database_id] bigint NULL,
    [storage_bytes] bigint NOT NULL,
    [growth1d_bytes] bigint NOT NULL,
    [growth30d_bytes] bigint NOT NULL,
    [document_count] bigint NOT NULL,
    [library_count] int NOT NULL,
    [list_count] int NOT NULL,
    [version_bytes] bigint NOT NULL,
    [recycle_bin_bytes] bigint NOT NULL,
    [last_content_modified] datetime2 NULL,
    [request_count30d] bigint NOT NULL,
    [active_user30d] int NOT NULL,
    [slow_request_count30d] bigint NOT NULL,
    [risk_score] decimal(10,2) NOT NULL,
    [recommendation] nvarchar(100) NULL,
    [recommendation_reason] nvarchar(max) NULL,
    CONSTRAINT [pk_site_daily_snapshot] PRIMARY KEY ([id])
);
GO


CREATE TABLE [site_risk_score_daily] (
    [id] bigint NOT NULL IDENTITY,
    [score_date] datetime2 NOT NULL,
    [site_collection_id] bigint NOT NULL,
    [capacity_score] decimal(10,2) NOT NULL,
    [growth_score] decimal(10,2) NOT NULL,
    [traffic_score] decimal(10,2) NOT NULL,
    [slow_request_score] decimal(10,2) NOT NULL,
    [sql_pressure_score] decimal(10,2) NOT NULL,
    [operation_score] decimal(10,2) NOT NULL,
    [governance_score] decimal(10,2) NOT NULL,
    [total_score] decimal(10,2) NOT NULL,
    [recommendation] nvarchar(100) NULL,
    [reason_json] nvarchar(max) NULL,
    CONSTRAINT [pk_site_risk_score_daily] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sp_audit_event] (
    [id] bigint NOT NULL IDENTITY,
    [farm_id] nvarchar(100) NULL,
    [site_id] uniqueidentifier NOT NULL,
    [web_id] uniqueidentifier NULL,
    [list_id] uniqueidentifier NULL,
    [item_id] int NULL,
    [item_type] nvarchar(50) NULL,
    [event_type] nvarchar(50) NOT NULL,
    [action_category] nvarchar(50) NULL,
    [user_login] nvarchar(256) NULL,
    [doc_location] nvarchar(2000) NULL,
    [occurred_utc] datetime2 NOT NULL,
    [ingested_at] datetime2 NOT NULL,
    [event_data_xml] nvarchar(max) NULL,
    [dedup_key] nvarchar(64) NOT NULL,
    CONSTRAINT [pk_sp_audit_event] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sp_view_access] (
    [id] bigint NOT NULL IDENTITY,
    [farm_id] nvarchar(100) NULL,
    [site_id] uniqueidentifier NOT NULL,
    [user_login] nvarchar(256) NULL,
    [doc_location] nvarchar(2000) NULL,
    [item_id] int NULL,
    [access_date] datetime2 NOT NULL,
    [access_count] bigint NOT NULL,
    [first_at_utc] datetime2 NOT NULL,
    [last_at_utc] datetime2 NOT NULL,
    [group_key] nvarchar(64) NOT NULL,
    CONSTRAINT [pk_sp_view_access] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_ag_replica] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [ag_name] nvarchar(200) NULL,
    [replica_server] nvarchar(200) NULL,
    [database_name] nvarchar(200) NULL,
    [role] nvarchar(50) NULL,
    [synchronization_state] nvarchar(50) NULL,
    [synchronization_health] nvarchar(50) NULL,
    [send_queue_kb] bigint NOT NULL,
    [redo_queue_kb] bigint NOT NULL,
    [estimated_data_loss_seconds] int NULL,
    CONSTRAINT [pk_sql_ag_replica] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_backup_history] (
    [id] bigint NOT NULL IDENTITY,
    [sql_server_id] bigint NOT NULL,
    [database_name] nvarchar(200) NOT NULL,
    [backup_start] datetime2 NOT NULL,
    [backup_finish] datetime2 NOT NULL,
    [duration_minutes] int NOT NULL,
    [type] nvarchar(20) NOT NULL,
    [backup_size] bigint NOT NULL,
    [compressed_size] bigint NULL,
    CONSTRAINT [pk_sql_backup_history] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_connection_1min] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [database_name] nvarchar(200) NULL,
    [host_name] nvarchar(200) NULL,
    [login_name] nvarchar(200) NULL,
    [program_name] nvarchar(400) NULL,
    [status] nvarchar(50) NULL,
    [connection_count] int NOT NULL,
    CONSTRAINT [pk_sql_connection_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_database_log_1min] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [database_name] nvarchar(200) NOT NULL,
    [log_size_bytes] bigint NOT NULL,
    [log_used_bytes] bigint NOT NULL,
    [log_used_percent] decimal(10,2) NOT NULL,
    CONSTRAINT [pk_sql_database_log_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_deadlock_1min] (
    [id] bigint NOT NULL IDENTITY,
    [event_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [database_name] nvarchar(200) NULL,
    [victim_process] int NOT NULL,
    [application] nvarchar(400) NULL,
    [host_name] nvarchar(200) NULL,
    [input_buffer] nvarchar(max) NULL,
    CONSTRAINT [pk_sql_deadlock_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_file_io_1min] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [database_name] nvarchar(200) NULL,
    [file_type] nvarchar(20) NOT NULL,
    [physical_name] nvarchar(1000) NULL,
    [read_latency_ms] decimal(10,2) NOT NULL,
    [write_latency_ms] decimal(10,2) NOT NULL,
    [size_on_disk_bytes] bigint NOT NULL,
    CONSTRAINT [pk_sql_file_io_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_index_health] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [database_name] nvarchar(200) NULL,
    [kind] nvarchar(30) NOT NULL,
    [object_name] nvarchar(400) NULL,
    [index_name] nvarchar(400) NULL,
    [metric] decimal(18,2) NOT NULL,
    [detail] nvarchar(max) NULL,
    CONSTRAINT [pk_sql_index_health] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_perf_1min] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [cpu_percent] decimal(10,2) NULL,
    [memory_used_mb] bigint NULL,
    [batch_requests_per_sec] decimal(18,2) NULL,
    [transactions_per_sec] decimal(18,2) NULL,
    [compilations_per_sec] decimal(18,2) NULL,
    [recompilations_per_sec] decimal(18,2) NULL,
    [buffer_cache_hit_ratio] decimal(10,2) NULL,
    [page_life_expectancy_sec] bigint NULL,
    [user_connections] int NULL,
    [lock_waits_per_sec] decimal(18,2) NULL,
    [latch_waits_per_sec] decimal(18,2) NULL,
    [host_cpu_percent] decimal(10,2) NULL,
    [physical_memory_mb] bigint NULL,
    [available_physical_memory_mb] bigint NULL,
    [volume_metrics_json] nvarchar(max) NULL,
    CONSTRAINT [pk_sql_perf_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_perf_hourly] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [sample_count] int NOT NULL,
    [cpu_avg] decimal(10,2) NULL,
    [cpu_p95] decimal(10,2) NULL,
    [cpu_max] decimal(10,2) NULL,
    [memory_used_avg_mb] bigint NULL,
    [batch_requests_avg] decimal(18,2) NULL,
    [batch_requests_p95] decimal(18,2) NULL,
    [transactions_avg] decimal(18,2) NULL,
    [compilations_avg] decimal(18,2) NULL,
    [recompilations_avg] decimal(18,2) NULL,
    [buffer_cache_hit_ratio_avg] decimal(10,2) NULL,
    [page_life_expectancy_min_sec] bigint NULL,
    [page_life_expectancy_avg_sec] bigint NULL,
    [user_connections_avg] int NULL,
    [user_connections_peak] int NULL,
    [lock_waits_p95] decimal(18,2) NULL,
    [latch_waits_p95] decimal(18,2) NULL,
    [host_cpu_avg] decimal(10,2) NULL,
    [host_cpu_p95] decimal(10,2) NULL,
    [physical_memory_mb] bigint NULL,
    [available_physical_memory_min_mb] bigint NULL,
    [available_physical_memory_avg_percent] decimal(10,2) NULL,
    CONSTRAINT [pk_sql_perf_hourly] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_request_1min] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [database_name] nvarchar(200) NULL,
    [active_requests] int NOT NULL,
    [blocked_sessions] int NOT NULL,
    [max_blocking_seconds] int NOT NULL,
    [total_cpu_ms] bigint NOT NULL,
    [total_elapsed_ms] bigint NOT NULL,
    [total_reads] bigint NOT NULL,
    [total_writes] bigint NOT NULL,
    CONSTRAINT [pk_sql_request_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_tempdb_1min] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [total_size_bytes] bigint NOT NULL,
    [used_bytes] bigint NOT NULL,
    [version_store_bytes] bigint NOT NULL,
    [user_objects_bytes] bigint NOT NULL,
    [internal_objects_bytes] bigint NOT NULL,
    [used_percent] decimal(10,2) NOT NULL,
    CONSTRAINT [pk_sql_tempdb_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_top_query] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [query_hash] nvarchar(64) NOT NULL,
    [database_name] nvarchar(200) NULL,
    [execution_count] bigint NOT NULL,
    [total_worker_time_ms] bigint NOT NULL,
    [total_elapsed_time_ms] bigint NOT NULL,
    [total_logical_reads] bigint NOT NULL,
    [total_logical_writes] bigint NOT NULL,
    [avg_worker_time_ms] bigint NOT NULL,
    [avg_elapsed_time_ms] bigint NOT NULL,
    [sql_text] nvarchar(max) NULL,
    [query_plan_xml] nvarchar(max) NULL,
    CONSTRAINT [pk_sql_top_query] PRIMARY KEY ([id])
);
GO


CREATE TABLE [sql_wait_delta_5min] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [sql_server_id] bigint NOT NULL,
    [wait_type] nvarchar(120) NOT NULL,
    [waiting_tasks_delta] bigint NOT NULL,
    [wait_time_ms_delta] bigint NOT NULL,
    [signal_wait_time_ms_delta] bigint NOT NULL,
    CONSTRAINT [pk_sql_wait_delta_5min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [uls_log_raw] (
    [id] bigint NOT NULL IDENTITY,
    [server_id] bigint NOT NULL,
    [timestamp] datetime2 NOT NULL,
    [process] nvarchar(200) NULL,
    [product] nvarchar(200) NULL,
    [category] nvarchar(200) NULL,
    [level] nvarchar(30) NULL,
    [correlation_id] nvarchar(64) NULL,
    [message] nvarchar(max) NULL,
    [server_name] nvarchar(100) NULL,
    [occurrence_count] int NOT NULL,
    [line_key] nvarchar(200) NOT NULL,
    CONSTRAINT [pk_uls_log_raw] PRIMARY KEY ([id])
);
GO


CREATE TABLE [uls_log_summary] (
    [id] bigint NOT NULL IDENTITY,
    [bucket_start] datetime2 NOT NULL,
    [server_id] bigint NOT NULL,
    [server_name] nvarchar(100) NULL,
    [product] nvarchar(200) NULL,
    [category] nvarchar(200) NULL,
    [level] nvarchar(30) NOT NULL,
    [event_count] bigint NOT NULL,
    [distinct_correlation_count] int NOT NULL,
    [sample_message] nvarchar(4000) NULL,
    [sample_correlation_id] nvarchar(64) NULL,
    [first_seen_utc] datetime2 NOT NULL,
    [last_seen_utc] datetime2 NOT NULL,
    CONSTRAINT [pk_uls_log_summary] PRIMARY KEY ([id])
);
GO


CREATE TABLE [w3wp_process_1min] (
    [id] bigint NOT NULL IDENTITY,
    [collect_time] datetime2 NOT NULL,
    [server_id] bigint NOT NULL,
    [app_pool_name] nvarchar(200) NOT NULL,
    [process_id] int NULL,
    [process_instance] nvarchar(100) NOT NULL,
    [cpu_percent] decimal(10,2) NULL,
    [private_bytes] bigint NULL,
    [working_set_bytes] bigint NULL,
    [thread_count] int NULL,
    [handle_count] int NULL,
    [gc_time_percent] decimal(10,2) NULL,
    CONSTRAINT [pk_w3wp_process_1min] PRIMARY KEY ([id])
);
GO


CREATE TABLE [web_application] (
    [id] bigint NOT NULL IDENTITY,
    [environment_id] bigint NOT NULL,
    [sp_id] uniqueidentifier NULL,
    [name] nvarchar(200) NOT NULL,
    [url] nvarchar(500) NOT NULL,
    [host] nvarchar(200) NULL,
    [app_pool] nvarchar(200) NULL,
    [is_active] bit NOT NULL,
    CONSTRAINT [pk_web_application] PRIMARY KEY ([id])
);
GO


CREATE TABLE [windows_service_status] (
    [id] bigint NOT NULL IDENTITY,
    [server_id] bigint NOT NULL,
    [collect_time] datetime2 NOT NULL,
    [service_name] nvarchar(200) NOT NULL,
    [display_name] nvarchar(300) NULL,
    [status] nvarchar(30) NOT NULL,
    CONSTRAINT [pk_windows_service_status] PRIMARY KEY ([id])
);
GO


CREATE TABLE [worker_heartbeat] (
    [id] bigint NOT NULL,
    [started_utc] datetime2 NOT NULL,
    [last_seen_utc] datetime2 NOT NULL,
    [status] nvarchar(30) NOT NULL,
    [version] nvarchar(50) NULL,
    CONSTRAINT [pk_worker_heartbeat] PRIMARY KEY ([id])
);
GO


CREATE TABLE [agent_token] (
    [id] bigint NOT NULL IDENTITY,
    [agent_id] nvarchar(100) NOT NULL,
    [server_node_id] bigint NULL,
    [token_hash] nvarchar(128) NOT NULL,
    [server_role] nvarchar(50) NULL,
    [enabled] bit NOT NULL,
    [expires_at] datetime2 NULL,
    [created_at] datetime2 NOT NULL,
    CONSTRAINT [pk_agent_token] PRIMARY KEY ([id]),
    CONSTRAINT [fk_agent_token_server_node_server_node_id] FOREIGN KEY ([server_node_id]) REFERENCES [server_node] ([id]) ON DELETE NO ACTION
);
GO


CREATE UNIQUE INDEX [ix_access_collector_state_collector_key] ON [access_collector_state] ([collector_key]);
GO


CREATE UNIQUE INDEX [ix_agent_token_agent_id] ON [agent_token] ([agent_id]);
GO


CREATE INDEX [ix_agent_token_server_node_id] ON [agent_token] ([server_node_id]);
GO


CREATE INDEX [ix_alert_event_status_alert_level_object_type_last_triggered_at] ON [alert_event] ([status], [alert_level], [object_type], [last_triggered_at]);
GO


CREATE UNIQUE INDEX [ix_alert_rule_rule_code] ON [alert_rule] ([rule_code]);
GO


CREATE UNIQUE INDEX [ix_alert_runtime_state_rule_id_object_type_object_id] ON [alert_runtime_state] ([rule_id], [object_type], [object_id]) WHERE [object_id] IS NOT NULL;
GO


CREATE INDEX [ix_app_pool_status_collect_time_server_id] ON [app_pool_status] ([collect_time], [server_id]);
GO


CREATE UNIQUE INDEX [ix_archive_agent_site_agent_id_site_url] ON [archive_agent_site] ([agent_id], [site_url]);
GO


CREATE INDEX [ix_archive_agent_site_site_url] ON [archive_agent_site] ([site_url]);
GO


CREATE UNIQUE INDEX [ix_archive_agent_worker_agent_id_worker_slot] ON [archive_agent_worker] ([agent_id], [worker_slot]);
GO


CREATE INDEX [ix_archive_agent_worker_site_url_status] ON [archive_agent_worker] ([site_url], [status]);
GO


CREATE INDEX [ix_archive_item_policy_id_original_url_status] ON [archive_item] ([policy_id], [original_url], [status]);
GO


CREATE INDEX [ix_archive_item_site_url_status] ON [archive_item] ([site_url], [status]);
GO


CREATE INDEX [ix_archive_item_status] ON [archive_item] ([status]);
GO


CREATE INDEX [ix_archive_item_status_policy_id] ON [archive_item] ([status], [policy_id]);
GO


CREATE INDEX [ix_archive_item_status_site_url] ON [archive_item] ([status], [site_url]);
GO


CREATE UNIQUE INDEX [ix_archive_item_url_hash] ON [archive_item] ([url_hash]) WHERE [url_hash] IS NOT NULL;
GO


CREATE INDEX [ix_archive_job_archive_id_job_type_status] ON [archive_job] ([archive_id], [job_type], [status]);
GO


CREATE INDEX [ix_archive_job_site_url_status] ON [archive_job] ([site_url], [status]) INCLUDE ([priority], [lease_until], [lease_owner], [claim_version], [job_type], [archive_id], [bytes_processed]);
GO


CREATE INDEX [ix_archive_job_status_job_type_priority] ON [archive_job] ([status], [job_type], [priority]);
GO


CREATE INDEX [ix_archive_open_audit_archive_id_occurred_utc] ON [archive_open_audit] ([archive_id], [occurred_utc]);
GO


CREATE INDEX [ix_archive_scan_item_policy_id_review_status] ON [archive_scan_item] ([policy_id], [review_status]);
GO


CREATE UNIQUE INDEX [ix_archive_scan_item_run_id_full_url_norm] ON [archive_scan_item] ([run_id], [full_url_norm]);
GO


CREATE INDEX [ix_archive_scan_state_site_url] ON [archive_scan_state] ([site_url]);
GO


CREATE INDEX [ix_archive_site_tree_site_path] ON [archive_site_tree] ([site_path]);
GO


CREATE UNIQUE INDEX [ix_archive_site_tree_site_url_path] ON [archive_site_tree] ([site_url], [path]);
GO


CREATE INDEX [ix_availability_probe_result_success_started_utc] ON [availability_probe_result] ([success], [started_utc]);
GO


CREATE INDEX [ix_availability_probe_result_target_id_started_utc] ON [availability_probe_result] ([target_id], [started_utc]);
GO


CREATE INDEX [ix_availability_probe_target_enabled_updated_utc] ON [availability_probe_target] ([enabled], [updated_utc]);
GO


CREATE INDEX [ix_capacity_change_event_environment_id_occurred_utc] ON [capacity_change_event] ([environment_id], [occurred_utc]);
GO


CREATE INDEX [ix_capacity_change_event_occurred_utc] ON [capacity_change_event] ([occurred_utc]);
GO


CREATE UNIQUE INDEX [ix_capacity_hourly_bucket_start_server_id] ON [capacity_hourly] ([bucket_start], [server_id]);
GO


CREATE INDEX [ix_client_latency_observation_recorded_at_utc] ON [client_latency_observation] ([recorded_at_utc]);
GO


CREATE UNIQUE INDEX [ix_content_db_daily_snapshot_snapshot_date_content_database_id] ON [content_db_daily_snapshot] ([snapshot_date], [content_database_id]);
GO


CREATE INDEX [ix_dirty_aggregation_window_processed_bucket_start] ON [dirty_aggregation_window] ([processed], [bucket_start]);
GO


CREATE UNIQUE INDEX [ix_doc_access_summary_doc_url_norm] ON [doc_access_summary] ([doc_url_norm]);
GO


CREATE INDEX [ix_doc_access_summary_site_url_last_access_utc] ON [doc_access_summary] ([site_url], [last_access_utc]);
GO


CREATE UNIQUE INDEX [ix_environment_code] ON [environment] ([code]);
GO


CREATE INDEX [ix_event_log_raw_line_key] ON [event_log_raw] ([line_key]);
GO


CREATE INDEX [ix_event_log_raw_time_created_server_id_log_name] ON [event_log_raw] ([time_created], [server_id], [log_name]);
GO


CREATE INDEX [ix_iis_request_raw_is_anomaly_request_time] ON [iis_request_raw] ([is_anomaly], [request_time]);
GO


CREATE UNIQUE INDEX [ix_iis_request_raw_line_key] ON [iis_request_raw] ([line_key]);
GO


CREATE INDEX [ix_iis_request_raw_request_time_site_collection_id_request_type_status_code] ON [iis_request_raw] ([request_time], [site_collection_id], [request_type], [status_code]);
GO


CREATE INDEX [ix_iis_request_raw_request_time_time_taken_ms] ON [iis_request_raw] ([request_time], [time_taken_ms]);
GO


CREATE INDEX [ix_iis_request_raw_request_time_username_action] ON [iis_request_raw] ([request_time], [username], [action]);
GO


CREATE INDEX [ix_iis_user_activity_5min_bucket_start_client_family_is_web_dav] ON [iis_user_activity_5min] ([bucket_start], [client_family], [is_web_dav]);
GO


CREATE INDEX [ix_iis_user_activity_5min_bucket_start_site_collection_id] ON [iis_user_activity_5min] ([bucket_start], [site_collection_id]);
GO


CREATE INDEX [ix_iis_user_activity_5min_bucket_start_username] ON [iis_user_activity_5min] ([bucket_start], [username]);
GO


CREATE UNIQUE INDEX [ix_iis_user_activity_5min_group_key] ON [iis_user_activity_5min] ([group_key]);
GO


CREATE UNIQUE INDEX [ix_ingest_batch_batch_id] ON [ingest_batch] ([batch_id]);
GO


CREATE INDEX [ix_load_test_run_started_utc] ON [load_test_run] ([started_utc]);
GO


CREATE UNIQUE INDEX [ix_load_test_step_run_id_percent_of_target] ON [load_test_step] ([run_id], [percent_of_target]);
GO


CREATE INDEX [ix_maintenance_window_start_utc_end_utc] ON [maintenance_window] ([start_utc], [end_utc]);
GO


CREATE INDEX [ix_metric_baseline_metric_name_scope_day_of_week_hour] ON [metric_baseline] ([metric_name], [scope], [day_of_week], [hour]);
GO


CREATE INDEX [ix_process_forensics_snapshot_primary_process_name_collect_time] ON [process_forensics_snapshot] ([primary_process_name], [collect_time]);
GO


CREATE INDEX [ix_process_forensics_snapshot_server_id_collect_time] ON [process_forensics_snapshot] ([server_id], [collect_time]);
GO


CREATE INDEX [ix_request_5min_summary_bucket_start_site_collection_id_request_type] ON [request_5min_summary] ([bucket_start], [site_collection_id], [request_type]);
GO


CREATE INDEX [ix_request_daily_summary_bucket_start_site_collection_id_request_type] ON [request_daily_summary] ([bucket_start], [site_collection_id], [request_type]);
GO


CREATE INDEX [ix_request_hourly_summary_bucket_start_site_collection_id_request_type] ON [request_hourly_summary] ([bucket_start], [site_collection_id], [request_type]);
GO


CREATE INDEX [ix_request_quality_5min_bucket_start_server_id_request_type] ON [request_quality_5min] ([bucket_start], [server_id], [request_type]);
GO


CREATE UNIQUE INDEX [ix_server_node_agent_id] ON [server_node] ([agent_id]) WHERE [agent_id] IS NOT NULL;
GO


CREATE INDEX [ix_server_perf_1min_collect_time_server_id] ON [server_perf_1min] ([collect_time], [server_id]);
GO


CREATE UNIQUE INDEX [ix_server_perf_detail_1min_collect_time_server_id] ON [server_perf_detail_1min] ([collect_time], [server_id]);
GO


CREATE UNIQUE INDEX [ix_server_perf_hourly_bucket_start_server_id] ON [server_perf_hourly] ([bucket_start], [server_id]);
GO


CREATE INDEX [ix_sharepoint_health_finding_snapshot_id_severity] ON [sharepoint_health_finding] ([snapshot_id], [severity]);
GO


CREATE UNIQUE INDEX [ix_sharepoint_health_hourly_bucket_start_server_id] ON [sharepoint_health_hourly] ([bucket_start], [server_id]);
GO


CREATE UNIQUE INDEX [ix_sharepoint_health_snapshot_collector_id_collected_at_utc] ON [sharepoint_health_snapshot] ([collector_id], [collected_at_utc]);
GO


CREATE INDEX [ix_sharepoint_health_snapshot_machine_name_collected_at_utc] ON [sharepoint_health_snapshot] ([machine_name], [collected_at_utc]);
GO


CREATE INDEX [ix_sharepoint_health_snapshot_server_node_id_collected_at_utc] ON [sharepoint_health_snapshot] ([server_node_id], [collected_at_utc]);
GO


CREATE UNIQUE INDEX [ix_sharepoint_service_status_snapshot_id_service_name] ON [sharepoint_service_status] ([snapshot_id], [service_name]);
GO


CREATE INDEX [ix_site_collection_host_path] ON [site_collection] ([host], [path]);
GO


CREATE UNIQUE INDEX [ix_site_daily_snapshot_snapshot_date_site_collection_id] ON [site_daily_snapshot] ([snapshot_date], [site_collection_id]);
GO


CREATE UNIQUE INDEX [ix_site_risk_score_daily_score_date_site_collection_id] ON [site_risk_score_daily] ([score_date], [site_collection_id]);
GO


CREATE UNIQUE INDEX [ix_sp_audit_event_dedup_key] ON [sp_audit_event] ([dedup_key]);
GO


CREATE INDEX [ix_sp_audit_event_occurred_utc_event_type] ON [sp_audit_event] ([occurred_utc], [event_type]);
GO


CREATE INDEX [ix_sp_audit_event_occurred_utc_user_login] ON [sp_audit_event] ([occurred_utc], [user_login]);
GO


CREATE INDEX [ix_sp_audit_event_site_id_occurred_utc] ON [sp_audit_event] ([site_id], [occurred_utc]);
GO


CREATE INDEX [ix_sp_view_access_access_date_doc_location] ON [sp_view_access] ([access_date], [doc_location]);
GO


CREATE INDEX [ix_sp_view_access_access_date_user_login] ON [sp_view_access] ([access_date], [user_login]);
GO


CREATE UNIQUE INDEX [ix_sp_view_access_group_key] ON [sp_view_access] ([group_key]);
GO


CREATE INDEX [ix_sql_ag_replica_collect_time_sql_server_id] ON [sql_ag_replica] ([collect_time], [sql_server_id]);
GO


CREATE INDEX [ix_sql_backup_history_database_name_backup_finish] ON [sql_backup_history] ([database_name], [backup_finish]);
GO


CREATE INDEX [ix_sql_connection_1min_collect_time_database_name_host_name_program_name] ON [sql_connection_1min] ([collect_time], [database_name], [host_name], [program_name]);
GO


CREATE INDEX [ix_sql_connection_1min_server_time] ON [sql_connection_1min] ([sql_server_id], [collect_time]) INCLUDE ([database_name], [connection_count]);
GO


CREATE INDEX [ix_sql_deadlock_1min_event_time_sql_server_id_database_name] ON [sql_deadlock_1min] ([event_time], [sql_server_id], [database_name]);
GO


CREATE INDEX [ix_sql_file_io_1min_server_time] ON [sql_file_io_1min] ([sql_server_id], [collect_time]) INCLUDE ([database_name], [file_type], [read_latency_ms], [write_latency_ms]);
GO


CREATE INDEX [ix_sql_index_health_collect_time_sql_server_id_kind] ON [sql_index_health] ([collect_time], [sql_server_id], [kind]);
GO


CREATE UNIQUE INDEX [ix_sql_perf_1min_collect_time_sql_server_id] ON [sql_perf_1min] ([collect_time], [sql_server_id]);
GO


CREATE UNIQUE INDEX [ix_sql_perf_hourly_bucket_start_sql_server_id] ON [sql_perf_hourly] ([bucket_start], [sql_server_id]);
GO


CREATE INDEX [ix_sql_request_1min_collect_time_database_name] ON [sql_request_1min] ([collect_time], [database_name]);
GO


CREATE INDEX [ix_sql_request_1min_server_time] ON [sql_request_1min] ([sql_server_id], [collect_time]) INCLUDE ([database_name], [active_requests], [blocked_sessions], [max_blocking_seconds]);
GO


CREATE INDEX [ix_sql_tempdb_1min_collect_time_sql_server_id] ON [sql_tempdb_1min] ([collect_time], [sql_server_id]);
GO


CREATE INDEX [ix_sql_top_query_collect_time_sql_server_id_query_hash] ON [sql_top_query] ([collect_time], [sql_server_id], [query_hash]);
GO


CREATE INDEX [ix_sql_wait_delta_5min_server_time] ON [sql_wait_delta_5min] ([sql_server_id], [bucket_start]) INCLUDE ([wait_type], [waiting_tasks_delta], [wait_time_ms_delta], [signal_wait_time_ms_delta]);
GO


CREATE INDEX [ix_uls_log_raw_line_key] ON [uls_log_raw] ([line_key]);
GO


CREATE INDEX [ix_uls_log_raw_timestamp_server_id_level] ON [uls_log_raw] ([timestamp], [server_id], [level]);
GO


CREATE INDEX [ix_uls_log_summary_bucket_start_product_category] ON [uls_log_summary] ([bucket_start], [product], [category]);
GO


CREATE INDEX [ix_uls_log_summary_bucket_start_server_id_level] ON [uls_log_summary] ([bucket_start], [server_id], [level]);
GO


CREATE UNIQUE INDEX [ix_w3wp_process_1min_collect_time_server_id_process_instance] ON [w3wp_process_1min] ([collect_time], [server_id], [process_instance]);
GO


CREATE INDEX [ix_windows_service_status_collect_time_server_id] ON [windows_service_status] ([collect_time], [server_id]);
GO


