/*
  47_repoint_site_url.sql

  现场事故（2026-09-22）：第二台 SP 农场（WIN-BTK47LMFDFJ）是虚拟机，IP 从 192.0.2.1 变成
  192.0.2.4 之后，SharePoint 自己把 Web 应用的地址改成了新 IP
  （Get-SPAlternateURL 只剩 http://192.0.2.4，Get-SPSite("http://192.0.2.1/...")
   直接报"找不到带有 Id or Url 的 SPSite 对象"），
  于是所有**按老 URL 存起来**的引用全部失效：策略、归档台账、任务、Agent 站点绑定、
  访问汇总 —— 该农场的 SOM 复核/归档/还原都会失败。

  本脚本把中心库里指向老地址的 site_url 一律改成当前地址。**改 IP 后要重跑一次**
  （生产环境应该用稳定的 DNS 名做 AAM，从根上避免这类漂移；测试 VM 只能这样修）。

  幂等：只改等于 @old 前缀的行；重复执行无副作用。
*/
SET NOCOUNT ON;

DECLARE @old sysname = 'http://192.0.2.1';
DECLARE @new sysname = 'http://192.0.2.4';

IF @old = @new
BEGIN
    PRINT 'old = new，无需处理';
    RETURN;
END

DECLARE @sql nvarchar(max) = N'';

-- 简单列：整值替换（保留路径：REPLACE 前缀即可）
SET @sql = @sql + N'
UPDATE archive_item SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
UPDATE archive_job SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
UPDATE archive_scan_item SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
UPDATE archive_scan_state SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
UPDATE archive_agent_site SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
UPDATE archive_agent_worker SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
UPDATE archive_site_tree SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
UPDATE doc_access_summary SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
UPDATE access_collector_state SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
UPDATE archive_policy SET scope_site_url = REPLACE(scope_site_url, @old, @new) WHERE scope_site_url LIKE @old + ''%'';
UPDATE server_node SET site_url = REPLACE(site_url, @old, @new) WHERE site_url LIKE @old + ''%'';
';

EXEC sp_executesql @sql, N'@old sysname, @new sysname', @old = @old, @new = @new;

PRINT 'repoint_site_url 完成: ' + @old + ' -> ' + @new;

SELECT 'archive_item' t, COUNT(*) n FROM archive_item WHERE site_url LIKE '%192.0.2.1%'
UNION ALL SELECT 'archive_job', COUNT(*) FROM archive_job WHERE site_url LIKE '%192.0.2.1%'
UNION ALL SELECT 'archive_policy', COUNT(*) FROM archive_policy WHERE scope_site_url LIKE '%192.0.2.1%'
UNION ALL SELECT 'archive_scan_item', COUNT(*) FROM archive_scan_item WHERE site_url LIKE '%192.0.2.1%'
UNION ALL SELECT 'doc_access_summary', COUNT(*) FROM doc_access_summary WHERE site_url LIKE '%192.0.2.1%'
UNION ALL SELECT 'archive_agent_site', COUNT(*) FROM archive_agent_site WHERE site_url LIKE '%192.0.2.1%';
