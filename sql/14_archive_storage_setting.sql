-- ============================================================
-- 升级脚本：归档存储设置「DB 覆盖层」表（单行，幂等）
-- 管理页可在线编辑的安全子集：存储后端 / 存储根目录 / Azure 容器 / 还原入口 URL（覆盖 appsettings 默认）。
-- 加密密钥不在此表（仅 Archive:EncryptionKey 配置/密钥库管理）。
-- 有效值 = 本表覆盖 ?? 配置默认；后端/根目录改动需重启 API 才会重建存储单例。
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF OBJECT_ID('archive_storage_setting', 'U') IS NULL
BEGIN
    CREATE TABLE [archive_storage_setting] (
        [id] bigint NOT NULL IDENTITY,
        [backend] nvarchar(30) NULL,
        [storage_root] nvarchar(500) NULL,
        [azure_container] nvarchar(200) NULL,
        [restore_url_base] nvarchar(500) NULL,
        [updated_by] nvarchar(200) NULL,
        [updated_at] datetime2 NOT NULL,
        CONSTRAINT [pk_archive_storage_setting] PRIMARY KEY ([id])
    );
END
GO
