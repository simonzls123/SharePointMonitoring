/*
  46_access_url_plus_normalize.sql

  现场事故（2026-09-22）：IIS 日志的 cs-uri-stem 把路径中的空格记成 `+`
  （SharePoint 302 之后的实际请求：/sites/ArchTest01/Shared+Documents/acc-a.docx），
  而 URL 归一化只做 Uri.UnescapeDataString（不会把 `+` 还原成空格），
  于是访问记录落成 ...shared+documents... ，与归档项/候选的键 ...shared documents...
  永远对不上 —— "刚被访问过"的文档在访问热度判定里看起来是"从未访问"，会被错误归档。

  代码修复：AccessUrlNormalizer.Normalize 先做 `+` → 空格，再做 URL 解码（%2B 仍是字面加号）。
  本脚本把**历史数据**里的 `+` 键合并到空格键上。

  幂等：只处理仍含 `+` 的行；目标键已存在时按"取更晚的访问时间 / 更大的计数"合并。
*/
SET NOCOUNT ON;

IF OBJECT_ID('dbo.doc_access_summary') IS NULL
BEGIN
    PRINT 'doc_access_summary 不存在，跳过';
    RETURN;
END

DECLARE @id bigint, @oldKey nvarchar(400), @newKey nvarchar(400), @site nvarchar(500);
DECLARE @moved int = 0, @merged int = 0;

DECLARE cur CURSOR LOCAL FAST_FORWARD FOR
    SELECT id, doc_url_norm, REPLACE(doc_url_norm, '+', ' '), site_url
    FROM dbo.doc_access_summary
    WHERE doc_url_norm LIKE '%+%'
    ORDER BY id;

OPEN cur;
FETCH NEXT FROM cur INTO @id, @oldKey, @newKey, @site;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.doc_access_summary WHERE doc_url_norm = @newKey)
    BEGIN
        UPDATE t SET
            last_access_utc = CASE
                WHEN t.last_access_utc IS NULL THEN s.last_access_utc
                WHEN s.last_access_utc IS NULL THEN t.last_access_utc
                WHEN s.last_access_utc > t.last_access_utc THEN s.last_access_utc
                ELSE t.last_access_utc END,
            last_view_utc = CASE
                WHEN t.last_view_utc IS NULL THEN s.last_view_utc
                WHEN s.last_view_utc IS NULL THEN t.last_view_utc
                WHEN s.last_view_utc > t.last_view_utc THEN s.last_view_utc
                ELSE t.last_view_utc END,
            last_write_utc = CASE
                WHEN t.last_write_utc IS NULL THEN s.last_write_utc
                WHEN s.last_write_utc IS NULL THEN t.last_write_utc
                WHEN s.last_write_utc > t.last_write_utc THEN s.last_write_utc
                ELSE t.last_write_utc END,
            access_count_30d = CASE WHEN s.access_count_30d > t.access_count_30d THEN s.access_count_30d ELSE t.access_count_30d END,
            access_count_180d = CASE WHEN s.access_count_180d > t.access_count_180d THEN s.access_count_180d ELSE t.access_count_180d END,
            access_count_365d = CASE WHEN s.access_count_365d > t.access_count_365d THEN s.access_count_365d ELSE t.access_count_365d END,
            sources = CASE
                WHEN t.sources IS NULL OR t.sources = '' THEN s.sources
                WHEN s.sources IS NULL OR s.sources = '' THEN t.sources
                WHEN CHARINDEX(s.sources, t.sources) > 0 THEN t.sources
                ELSE LEFT(t.sources + ',' + s.sources, 200) END,
            updated_at = CASE WHEN s.updated_at > t.updated_at THEN s.updated_at ELSE t.updated_at END
        FROM dbo.doc_access_summary t
        JOIN dbo.doc_access_summary s ON s.id = @id
        WHERE t.doc_url_norm = @newKey;
        DELETE FROM dbo.doc_access_summary WHERE id = @id;
        SET @merged = @merged + 1;
    END
    ELSE
    BEGIN
        UPDATE dbo.doc_access_summary SET doc_url_norm = @newKey WHERE id = @id;
        SET @moved = @moved + 1;
    END
    FETCH NEXT FROM cur INTO @id, @oldKey, @newKey, @site;
END
CLOSE cur;
DEALLOCATE cur;

PRINT 'access_url_plus_normalize 完成：改写键 ' + CAST(@moved AS varchar(10)) + ' 行，合并 ' + CAST(@merged AS varchar(10)) + ' 行';

SELECT COUNT(*) AS 仍含加号的访问记录 FROM dbo.doc_access_summary WHERE doc_url_norm LIKE '%+%';
