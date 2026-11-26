-- 58_load_test_archive.sql
-- 容量压测档案：场景、档位、SLI、错误率和资源摘要；只存真实执行结果。
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.load_test_run', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.load_test_run
    (
        id                      bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_load_test_run PRIMARY KEY,
        name                    nvarchar(200) NOT NULL,
        target_url              nvarchar(1000) NOT NULL,
        scenario_json           nvarchar(max) NULL,
        target_concurrent_users int NOT NULL,
        status                  nvarchar(30) NOT NULL,
        started_utc             datetime2 NULL,
        finished_utc            datetime2 NULL,
        created_by              nvarchar(100) NULL,
        notes                   nvarchar(max) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_load_test_run_started' AND object_id=OBJECT_ID(N'dbo.load_test_run'))
    CREATE INDEX ix_load_test_run_started ON dbo.load_test_run(started_utc DESC);
GO

IF OBJECT_ID(N'dbo.load_test_step', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.load_test_step
    (
        id                  bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_load_test_step PRIMARY KEY,
        run_id              bigint NOT NULL,
        percent_of_target   int NOT NULL,
        concurrency         int NOT NULL,
        duration_seconds    int NOT NULL,
        request_count       bigint NOT NULL,
        error_count         bigint NOT NULL,
        rps_avg             decimal(18,3) NOT NULL,
        p50_ms              int NOT NULL,
        p75_ms              int NOT NULL,
        p95_ms              int NOT NULL,
        p99_ms              int NOT NULL,
        wfe_cpu_p95         decimal(10,2) NULL,
        sql_cpu_p95         decimal(10,2) NULL,
        status              nvarchar(30) NOT NULL,
        notes               nvarchar(max) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ux_load_test_step_run_percent' AND object_id=OBJECT_ID(N'dbo.load_test_step'))
    CREATE UNIQUE INDEX ux_load_test_step_run_percent ON dbo.load_test_step(run_id, percent_of_target);
GO
