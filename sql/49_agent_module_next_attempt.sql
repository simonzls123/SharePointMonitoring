/*
  49_agent_module_next_attempt.sql

  目的（2026-09-23）：模块化控制的"运行健康明细"在管理页看不见 ——
    · 中心 API 的 AgentModuleStatusDto 里没有 ConsecutiveFailures / LastSuccessUtc / LastErrorCode，
      Agent 明明一直在上报，绑定时被丢弃 → agent_module_runtime_status 相应列永远为 NULL；
    · 另外缺"下次重试时间"这一列，运维无法区分"模块坏了"还是"正在退避等待重试"。
  本脚本补 next_attempt_utc 列（幂等）。

  注意：如果是从 sql\01 全新建库，EF 模型（EnsureCreated）已包含该列，本脚本为 no-op。
  执行：农场机器上以农场账号跑（archive_center 无 DDL 权限）
        .\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Apply-SqlFileOnFarm.ps1 `
          -ScriptArguments '-SqlFile 49_agent_module_next_attempt.sql -WriteConfirm' ...
*/
SET NOCOUNT ON;

IF OBJECT_ID('dbo.agent_module_runtime_status', 'U') IS NULL
BEGIN
    PRINT 'agent_module_runtime_status 不存在，跳过（新建库由 EF 模型建表）';
    RETURN;
END

IF COL_LENGTH('dbo.agent_module_runtime_status', 'next_attempt_utc') IS NULL
BEGIN
    ALTER TABLE [dbo].[agent_module_runtime_status] ADD [next_attempt_utc] datetime2 NULL;
    PRINT '已添加列 next_attempt_utc';
END
ELSE
    PRINT '列 next_attempt_utc 已存在（幂等）';

SELECT COL_LENGTH('dbo.agent_module_runtime_status', 'next_attempt_utc') AS next_attempt_utc_len;
