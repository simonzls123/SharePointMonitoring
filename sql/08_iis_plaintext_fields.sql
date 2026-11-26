-- ============================================================
-- 升级脚本：IIS 明细字段去脱敏（重命名 + 加宽，幂等）
-- 内网环境保留明文，便于定位"哪个用户/IP/请求在拖慢系统"。
-- 列改名：username_hash -> username，client_ip_hash -> client_ip，uri_query_hash -> uri_query
-- 类型加宽：username nvarchar(256)，uri_query nvarchar(2000)（容纳完整用户名与查询串）
-- 对应实体：IisRequestRaw.Username / ClientIp / UriQuery
-- 用法：在 SharePointMonitoring 库执行本脚本
-- ============================================================

-- 1. 重命名列（仅当旧列存在且新列不存在时）
IF COL_LENGTH('iis_request_raw', 'username_hash') IS NOT NULL AND COL_LENGTH('iis_request_raw', 'username') IS NULL
    EXEC sp_rename 'iis_request_raw.username_hash', 'username', 'COLUMN';
GO
IF COL_LENGTH('iis_request_raw', 'client_ip_hash') IS NOT NULL AND COL_LENGTH('iis_request_raw', 'client_ip') IS NULL
    EXEC sp_rename 'iis_request_raw.client_ip_hash', 'client_ip', 'COLUMN';
GO
IF COL_LENGTH('iis_request_raw', 'uri_query_hash') IS NOT NULL AND COL_LENGTH('iis_request_raw', 'uri_query') IS NULL
    EXEC sp_rename 'iis_request_raw.uri_query_hash', 'uri_query', 'COLUMN';
GO

-- 2. 加宽列以容纳明文（重命名后才执行）
IF COL_LENGTH('iis_request_raw', 'username') IS NOT NULL
    ALTER TABLE [iis_request_raw] ALTER COLUMN [username] nvarchar(256) NULL;
GO
IF COL_LENGTH('iis_request_raw', 'uri_query') IS NOT NULL
    ALTER TABLE [iis_request_raw] ALTER COLUMN [uri_query] nvarchar(2000) NULL;
GO
