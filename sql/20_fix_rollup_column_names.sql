-- ============================================================
-- Upgrade 20: fix column-name drift in request_hourly_summary / request_daily_summary (real-env 2026-06-14)
-- Root cause: sql/07 created percentile/503 columns WITH underscores after digits
--   (p95_ms / p99_ms / status503_count), but EFCore.NamingConventions snake_case does NOT insert an
--   underscore at a digit->uppercase boundary, so EF maps the entity to [p95ms] / [p99ms] / [status503count]
--   (matching request_5min_summary, which is correct). The mismatch made RollupJob fail every cycle
--   ("Invalid column name 'status503count'/'p95ms'/'p99ms'"). Rename to the EF-expected names (idempotent).
-- Apply with: sqlcmd ... -f 65001 -i 20_fix_rollup_column_names.sql
-- ============================================================

IF COL_LENGTH('request_hourly_summary','p95_ms') IS NOT NULL AND COL_LENGTH('request_hourly_summary','p95ms') IS NULL
    EXEC sp_rename 'request_hourly_summary.p95_ms', 'p95ms', 'COLUMN';
IF COL_LENGTH('request_hourly_summary','p99_ms') IS NOT NULL AND COL_LENGTH('request_hourly_summary','p99ms') IS NULL
    EXEC sp_rename 'request_hourly_summary.p99_ms', 'p99ms', 'COLUMN';
IF COL_LENGTH('request_hourly_summary','status503_count') IS NOT NULL AND COL_LENGTH('request_hourly_summary','status503count') IS NULL
    EXEC sp_rename 'request_hourly_summary.status503_count', 'status503count', 'COLUMN';
GO

IF COL_LENGTH('request_daily_summary','p95_ms') IS NOT NULL AND COL_LENGTH('request_daily_summary','p95ms') IS NULL
    EXEC sp_rename 'request_daily_summary.p95_ms', 'p95ms', 'COLUMN';
IF COL_LENGTH('request_daily_summary','p99_ms') IS NOT NULL AND COL_LENGTH('request_daily_summary','p99ms') IS NULL
    EXEC sp_rename 'request_daily_summary.p99_ms', 'p99ms', 'COLUMN';
IF COL_LENGTH('request_daily_summary','status503_count') IS NOT NULL AND COL_LENGTH('request_daily_summary','status503count') IS NULL
    EXEC sp_rename 'request_daily_summary.status503_count', 'status503count', 'COLUMN';
GO
