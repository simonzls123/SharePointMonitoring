-- ============================================================
-- Upgrade 19: fix two pre-existing SQL Server schema bugs found in real-env testing (2026-06-14)
--   (1) metric_baseline table is MISSING on 155 -> AlertEvaluationJob/BaselineCalculationJob fail
--       every cycle ("Invalid object name 'metric_baseline'"). Entity exists in EF model (auto on
--       SQLite EnsureCreated) but had no SQL Server DDL script. Create it (idempotent).
--   (2) aggregation_checkpoint.id is NOT an IDENTITY column on 155 -> BackfillAggregationJob's
--       checkpoint INSERT fails with error 515 (NULL into 'id'), which aborted the whole 5-min
--       aggregation cycle (incl. ULS aggregation). Table is empty (inserts always failed), so it is
--       safe to drop+recreate with IDENTITY. Idempotent: only when id lacks IDENTITY.
-- Apply with: sqlcmd ... -f 65001 -i 19_fix_missing_and_identity.sql   (UTF-8)
-- ============================================================

IF OBJECT_ID('metric_baseline','U') IS NULL
BEGIN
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
    CREATE INDEX [ix_metric_baseline_lookup] ON [metric_baseline] ([metric_name],[scope],[day_of_week],[hour]);
END
GO

-- Fix aggregation_checkpoint.id missing IDENTITY (drop+recreate; table is empty operational watermark)
IF OBJECT_ID('aggregation_checkpoint','U') IS NOT NULL
   AND COLUMNPROPERTY(OBJECT_ID('aggregation_checkpoint'),'id','IsIdentity') = 0
    DROP TABLE [aggregation_checkpoint];
GO
IF OBJECT_ID('aggregation_checkpoint','U') IS NULL
BEGIN
    CREATE TABLE [aggregation_checkpoint] (
        [id] int NOT NULL IDENTITY,
        [last_aggregated_bucket] datetime2 NOT NULL,
        [updated_at] datetime2 NOT NULL,
        CONSTRAINT [pk_aggregation_checkpoint] PRIMARY KEY ([id])
    );
END
GO
