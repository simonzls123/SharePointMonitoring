-- ============================================================
-- Upgrade 45: 修复历史脏数据 —— archive_job.site_url 为空导致任务永远领不到
--
-- 背景：早期版本"手工归档/还原"创建任务时漏写 site_url，而 Agent 的 claim 条件
--   WHERE [site_url] IN (SELECT [site_url] FROM [archive_agent_site] WHERE [agent_id] = @agentId)
-- 对 NULL 永远不匹配 → 这些任务在界面上一直显示"待处理/运行中"，实际永远不会被任何 Agent 领取。
-- 现场实证（2026-09-22）：job 23443 / 23450（Restore，2026-09-19 创建）site_url 为 NULL，
-- 卡了 3 天，Agent 日志里从来没有领取记录。
--
-- 修复方式：用归档项自己的 site_url 回填（归档项一定知道它属于哪个网站集），
-- 保持 claim 的严格语义（不改成"NULL 谁都能领"，否则会被别的农场的 Agent 领走并失败）。
--
-- 幂等可重跑；只 UPDATE site_url 为空的非终态任务。
-- ============================================================
SET XACT_ABORT ON;
GO

-- 1. 先看要修多少（也作为运维留痕）
SELECT
    j.[status],
    COUNT(*) AS [pending_jobs_without_site]
FROM [dbo].[archive_job] j
WHERE j.[site_url] IS NULL
  AND j.[status] NOT IN (N'Completed', N'Failed', N'Superseded', N'Cancelled')
GROUP BY j.[status];
GO

-- 2. 回填：非终态 + site_url 为空 + 归档项有 site_url
UPDATE j
SET j.[site_url] = i.[site_url]
FROM [dbo].[archive_job] j
INNER JOIN [dbo].[archive_item] i ON i.[archive_id] = j.[archive_id]
WHERE j.[site_url] IS NULL
  AND j.[status] NOT IN (N'Completed', N'Failed', N'Superseded', N'Cancelled')
  AND i.[site_url] IS NOT NULL
  AND LTRIM(RTRIM(i.[site_url])) <> N'';
GO

-- 3. 回读：还有什么没救回来的（应为 0，或只剩归档项本身也没有 site_url 的脏数据）
SELECT
    j.[id], j.[archive_id], j.[job_type], j.[status], j.[requested_at]
FROM [dbo].[archive_job] j
WHERE j.[site_url] IS NULL
  AND j.[status] NOT IN (N'Completed', N'Failed', N'Superseded', N'Cancelled')
ORDER BY j.[id];
GO
