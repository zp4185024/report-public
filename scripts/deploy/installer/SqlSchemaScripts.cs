// <copyright file="SqlSchemaScripts.cs" company="hd-report-center">
// SQL Server 幂等结构脚本常量：与 Apply-ReportConfigurationSchema.ps1 / Apply-ReusableDataAssetSchema.ps1
// 的 here-string T-SQL 逐字一致，由 DatabaseBootstrapper 按同样的“已存在保护 + 事务批次”语义执行。
// </copyright>
namespace HdReportCenter.Setup
{
    /// <summary>
    /// SQL Server 结构升级脚本原文：只收录脚本中实际下发数据库的 T-SQL 批次与校验查询，
    /// 文本保持与 PowerShell 源一致，便于现场比对差异；执行语义（批次、事务、超时）由引导器负责。
    /// </summary>
    internal static class SqlSchemaScripts
    {
        /// <summary>查询 dbo 下 4 张报表配置表是否存在的清单查询。</summary>
        public const string ConfigurationTableCheck =
@"SELECT name
FROM sys.tables
WHERE schema_id = SCHEMA_ID(N'dbo')
  AND name IN (N'RcReport', N'RcDataSource', N'RcDataset', N'RcReportParameter');";

        /// <summary>校验 4 张配置表必需列数量（应为 51）的查询。</summary>
        public const string ConfigurationSchemaCheck =
@"SELECT COUNT_BIG(1)
FROM sys.columns c
INNER JOIN sys.tables t ON t.object_id = c.object_id
WHERE t.schema_id = SCHEMA_ID(N'dbo')
  AND (
       (t.name = N'RcReport' AND c.name IN (N'Id', N'Code', N'Name', N'SheetName', N'DatasetCode', N'PreviewSettingsJson', N'ExportSettingsJson', N'Revision', N'IsEnabled', N'CreateTime', N'UpdateTime'))
    OR (t.name = N'RcDataSource' AND c.name IN (N'Id', N'Code', N'Name', N'DbType', N'ConnectionString', N'DefaultTimeoutSeconds', N'DefaultMaxRows', N'Revision', N'IsEnabled', N'CreateTime', N'UpdateTime'))
    OR (t.name = N'RcDataset' AND c.name IN (N'Id', N'DataSourceCode', N'Code', N'Name', N'QueryText', N'FieldSchemaJson', N'TimeoutSeconds', N'MaxRows', N'Revision', N'IsEnabled', N'CreateTime', N'UpdateTime'))
    OR (t.name = N'RcReportParameter' AND c.name IN (N'Id', N'ReportCode', N'Code', N'DisplayName', N'DataType', N'ControlType', N'SourceType', N'UrlKey', N'DefaultExpression', N'FixedValue', N'IsVisible', N'IsReadOnly', N'IsRequired', N'AllowUrlPrefill', N'DisplayOrder', N'CreateTime', N'UpdateTime'))
  );";

        /// <summary>事务内一次性创建 4 张报表配置表及其索引的 DDL 批次。</summary>
        public const string ConfigurationCreateTables =
@"CREATE TABLE dbo.RcReport
(
    Id bigint NOT NULL,
    Code nvarchar(64) NOT NULL,
    Name nvarchar(128) NOT NULL,
    SheetName nvarchar(128) NOT NULL,
    DatasetCode nvarchar(64) NOT NULL,
    PreviewSettingsJson nvarchar(max) NOT NULL,
    ExportSettingsJson nvarchar(max) NOT NULL,
    Revision int NOT NULL,
    IsEnabled bit NOT NULL,
    CreateTime datetime NULL,
    UpdateTime datetime NULL,
    CreateUserId bigint NULL,
    CreateUserName nvarchar(64) NULL,
    UpdateUserId bigint NULL,
    UpdateUserName nvarchar(64) NULL,
    CONSTRAINT PK_RcReport PRIMARY KEY (Id)
);
CREATE UNIQUE INDEX uk_RcReport_Code ON dbo.RcReport(Code);
CREATE INDEX index_RcReport_CT ON dbo.RcReport(CreateTime);

CREATE TABLE dbo.RcDataSource
(
    Id bigint NOT NULL,
    Code nvarchar(64) NOT NULL,
    Name nvarchar(128) NOT NULL,
    DbType nvarchar(32) NOT NULL,
    ConnectionString nvarchar(max) NOT NULL,
    DefaultTimeoutSeconds int NOT NULL,
    DefaultMaxRows int NOT NULL,
    Revision int NOT NULL,
    IsEnabled bit NOT NULL,
    CreateTime datetime NULL,
    UpdateTime datetime NULL,
    CreateUserId bigint NULL,
    CreateUserName nvarchar(64) NULL,
    UpdateUserId bigint NULL,
    UpdateUserName nvarchar(64) NULL,
    CONSTRAINT PK_RcDataSource PRIMARY KEY (Id)
);
CREATE UNIQUE INDEX uk_RcDataSource_Code ON dbo.RcDataSource(Code);
CREATE INDEX index_RcDataSource_CT ON dbo.RcDataSource(CreateTime);

CREATE TABLE dbo.RcDataset
(
    Id bigint NOT NULL,
    DataSourceCode nvarchar(64) NOT NULL,
    Code nvarchar(64) NOT NULL,
    Name nvarchar(128) NOT NULL,
    QueryText nvarchar(max) NOT NULL,
    FieldSchemaJson nvarchar(max) NOT NULL,
    TimeoutSeconds int NOT NULL,
    MaxRows int NOT NULL,
    Revision int NOT NULL,
    IsEnabled bit NOT NULL,
    CreateTime datetime NULL,
    UpdateTime datetime NULL,
    CreateUserId bigint NULL,
    CreateUserName nvarchar(64) NULL,
    UpdateUserId bigint NULL,
    UpdateUserName nvarchar(64) NULL,
    CONSTRAINT PK_RcDataset PRIMARY KEY (Id)
);
CREATE UNIQUE INDEX uk_RcDataset_Code ON dbo.RcDataset(Code);
CREATE INDEX index_RcDataset_CT ON dbo.RcDataset(CreateTime);

CREATE TABLE dbo.RcReportParameter
(
    Id bigint NOT NULL,
    ReportCode nvarchar(64) NOT NULL,
    Code nvarchar(64) NOT NULL,
    DisplayName nvarchar(128) NOT NULL,
    DataType nvarchar(32) NOT NULL,
    ControlType nvarchar(32) NOT NULL,
    SourceType nvarchar(16) NOT NULL,
    UrlKey nvarchar(64) NULL,
    DefaultExpression nvarchar(256) NULL,
    FixedValue nvarchar(1024) NULL,
    IsVisible bit NOT NULL,
    IsReadOnly bit NOT NULL,
    IsRequired bit NOT NULL,
    AllowUrlPrefill bit NOT NULL,
    DisplayOrder int NOT NULL,
    CreateTime datetime NULL,
    UpdateTime datetime NULL,
    CreateUserId bigint NULL,
    CreateUserName nvarchar(64) NULL,
    UpdateUserId bigint NULL,
    UpdateUserName nvarchar(64) NULL,
    CONSTRAINT PK_RcReportParameter PRIMARY KEY (Id)
);
CREATE UNIQUE INDEX uk_RcReportParameter_ReportCode_Code ON dbo.RcReportParameter(ReportCode, Code);
CREATE INDEX index_RcReportParameter_CT ON dbo.RcReportParameter(CreateTime);";

        /// <summary>事务内校验 4 张配置表已全部建成的查询。</summary>
        public const string ConfigurationVerifyCreated =
@"SELECT COUNT_BIG(1)
FROM sys.tables
WHERE schema_id = SCHEMA_ID(N'dbo')
  AND name IN (N'RcReport', N'RcDataSource', N'RcDataset', N'RcReportParameter');";

        /// <summary>可复用数据资产升级前置保护批次：缺旧表、重复编码、多数据集引用一律 THROW 中止。</summary>
        public const string ReusablePreflight =
@"IF OBJECT_ID(N'dbo.RcReport', N'U') IS NULL
    OR OBJECT_ID(N'dbo.RcDataSource', N'U') IS NULL
    OR OBJECT_ID(N'dbo.RcDataset', N'U') IS NULL
    OR OBJECT_ID(N'dbo.RcReportParameter', N'U') IS NULL
    THROW 51000, N'缺少旧版报表配置表，请先执行 Apply-ReportConfigurationSchema.ps1。', 1;

IF EXISTS (SELECT Code FROM dbo.RcDataset GROUP BY Code HAVING COUNT_BIG(1) > 1)
    THROW 51000, N'存在重复数据集编码，无法自动改为全局唯一编码。', 1;

IF COL_LENGTH(N'dbo.RcDataset', N'ReportCode') IS NOT NULL
    EXEC sys.sp_executesql N'
        IF EXISTS (SELECT ReportCode FROM dbo.RcDataset WHERE ReportCode IS NOT NULL GROUP BY ReportCode HAVING COUNT_BIG(1) > 1)
            THROW 51000, N''旧模型中一张报表存在多个数据集，无法自动选择主数据集。'', 1;

        IF EXISTS (
            SELECT 1
            FROM dbo.RcDataset d
            LEFT JOIN dbo.RcReport r ON r.Code = d.ReportCode
            WHERE d.ReportCode IS NOT NULL AND r.Id IS NULL)
            THROW 51000, N''存在引用未知报表的数据集，拒绝自动迁移。'', 1;';";

        /// <summary>判定可复用数据资产结构是否已升级完成（DatasetCode 列 + Revision 列 + 全局唯一索引）。</summary>
        public const string ReusableAlreadyUpgradedCheck =
@"SELECT CASE WHEN
    COL_LENGTH(N'dbo.RcReport', N'DatasetCode') IS NOT NULL
    AND COL_LENGTH(N'dbo.RcDataSource', N'Revision') IS NOT NULL
    AND COL_LENGTH(N'dbo.RcDataset', N'Revision') IS NOT NULL
    AND EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.RcDataset') AND name = N'uk_RcDataset_Code' AND is_unique = 1)
THEN 1 ELSE 0 END;";

        /// <summary>已升级结构的引用完整性校验批次：空引用与无效引用一律 THROW 中止。</summary>
        public const string ReusableUpgradedValidate =
@"IF EXISTS (SELECT 1 FROM dbo.RcReport WHERE NULLIF(DatasetCode, N'') IS NULL)
    THROW 51000, N'已升级结构中仍有报表未选择数据集。', 1;
IF EXISTS (
    SELECT 1 FROM dbo.RcReport r
    LEFT JOIN dbo.RcDataset d ON d.Code = r.DatasetCode
    WHERE d.Id IS NULL)
    THROW 51000, N'已升级结构中存在无效的数据集引用。', 1;";

        /// <summary>全局数据源/数据集结构升级 DDL 批次：加列、回填 DatasetCode、删旧索引并建全局唯一索引。</summary>
        public const string ReusableUpgradeBatch =
@"IF COL_LENGTH(N'dbo.RcReport', N'DatasetCode') IS NULL
    ALTER TABLE dbo.RcReport ADD DatasetCode nvarchar(64) NULL;

IF COL_LENGTH(N'dbo.RcDataSource', N'Revision') IS NULL
    ALTER TABLE dbo.RcDataSource ADD Revision int NOT NULL CONSTRAINT DF_RcDataSource_Revision DEFAULT (1);

IF COL_LENGTH(N'dbo.RcDataset', N'Revision') IS NULL
    ALTER TABLE dbo.RcDataset ADD Revision int NOT NULL CONSTRAINT DF_RcDataset_Revision DEFAULT (1);

IF COL_LENGTH(N'dbo.RcDataset', N'ReportCode') IS NOT NULL
BEGIN
    EXEC sys.sp_executesql N'
        UPDATE r
        SET DatasetCode = d.Code
        FROM dbo.RcReport r
        INNER JOIN dbo.RcDataset d ON d.ReportCode = r.Code
        WHERE NULLIF(r.DatasetCode, N'''') IS NULL;';

    ALTER TABLE dbo.RcDataset ALTER COLUMN ReportCode nvarchar(64) NULL;
END;

EXEC sys.sp_executesql N'
    IF EXISTS (SELECT 1 FROM dbo.RcReport WHERE NULLIF(DatasetCode, N'''') IS NULL)
        THROW 51000, N''至少一张报表没有可迁移的数据集引用。'', 1;

    IF EXISTS (
        SELECT 1 FROM dbo.RcReport r
        LEFT JOIN dbo.RcDataset d ON d.Code = r.DatasetCode
        WHERE d.Id IS NULL)
        THROW 51000, N''迁移后的报表数据集引用无效。'', 1;

    ALTER TABLE dbo.RcReport ALTER COLUMN DatasetCode nvarchar(64) NOT NULL;';

IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.RcDataset') AND name = N'uk_RcDataset_ReportCode_Code')
    DROP INDEX uk_RcDataset_ReportCode_Code ON dbo.RcDataset;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.RcDataset') AND name = N'uk_RcDataset_Code')
    CREATE UNIQUE INDEX uk_RcDataset_Code ON dbo.RcDataset(Code);";
    }
}
