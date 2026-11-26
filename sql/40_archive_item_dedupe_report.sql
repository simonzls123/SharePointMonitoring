-- ============================================================
-- 归档项幂等键重复报告（PRD v3 部署配套）
-- 背景：幂等键唯一索引 ux_archive_item_site_url(url_hash) 在存量库上可能因历史重复行无法创建；
--       迁移脚本 sql/34 会退化为非唯一索引并告警，**不删除任何数据**。
-- 用法：先跑【报告】确认影响面；确认后再按【合并建议】人工/审批执行。
-- ============================================================

-- ---------- 1. 报告：重复组与样本 ----------
SELECT COUNT_BIG(*) AS duplicate_groups,
       SUM(cnt) AS rows_involved
FROM (SELECT [url_hash], COUNT_BIG(*) AS cnt FROM [archive_item]
      WHERE [url_hash] IS NOT NULL GROUP BY [url_hash] HAVING COUNT_BIG(*) > 1) d;
GO

SELECT TOP (50)
       CONVERT(varchar(34), i.[url_hash], 1) AS url_hash,
       MIN(i.[site_url]) AS site_url,
       MIN(i.[original_url]) AS original_url,
       COUNT_BIG(*) AS rows_cnt,
       MIN(i.[status]) AS statuses,
       MIN(i.[archived_at]) AS first_archived,
       MAX(i.[archived_at]) AS last_archived
FROM [archive_item] i
WHERE i.[url_hash] IS NOT NULL
GROUP BY i.[url_hash]
HAVING COUNT_BIG(*) > 1
ORDER BY rows_cnt DESC, url_hash;
GO

-- ---------- 2. 合并建议（仅查询，不执行） ----------
-- 建议保留规则：优先保留 status='Archived' 且 archived_at 最新的一行（其归档内容最可信），其余视为冗余。
SELECT TOP (50)
       i.[archive_id] AS keep_archive_id,
       COUNT_BIG(*) - 1 AS redundant_rows,
       MIN(i.[original_url]) AS original_url,
       MAX(CASE WHEN i.[status] = 'Archived' THEN 1 ELSE 0 END) AS has_archived
FROM [archive_item] i
WHERE i.[url_hash] IN (
        SELECT [url_hash] FROM [archive_item]
        WHERE [url_hash] IS NOT NULL GROUP BY [url_hash] HAVING COUNT_BIG(*) > 1)
  AND i.[archive_id] IN (
        SELECT TOP (1) x.[archive_id] FROM [archive_item] x
        WHERE x.[url_hash] = i.[url_hash]
        ORDER BY CASE WHEN x.[status] = 'Archived' THEN 0 ELSE 1 END, x.[archived_at] DESC, x.[archive_id] DESC)
GROUP BY i.[archive_id]
ORDER BY redundant_rows DESC;
GO

-- ---------- 3.（可选，需人工确认后取消注释执行）按上述规则删除冗余行 ----------
-- 注意：删除前必须确认冗余行对应的归档存储内容已被保留行覆盖或已备份；本脚本不触碰归档存储。
-- DECLARE @deleted int = 0;
-- ;WITH ranked AS (
--     SELECT [archive_id], ROW_NUMBER() OVER (PARTITION BY [url_hash]
--         ORDER BY CASE WHEN [status] = 'Archived' THEN 0 ELSE 1 END, [archived_at] DESC, [archive_id] DESC) AS rn
--     FROM [archive_item] WHERE [url_hash] IS NOT NULL)
-- DELETE FROM [archive_item] WHERE [archive_id] IN (SELECT [archive_id] FROM ranked WHERE rn > 1);
-- PRINT CONCAT('已删除冗余行：', @@ROWCOUNT);
-- GO
-- 去重完成后重建唯一索引：
-- IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ux_archive_item_site_url' AND object_id=OBJECT_ID('archive_item'))
--     CREATE UNIQUE INDEX [ux_archive_item_site_url] ON [archive_item]([url_hash]) WHERE [url_hash] IS NOT NULL;
-- GO
