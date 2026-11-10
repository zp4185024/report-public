// Admin.NET 项目的版权、商标、专利和其他相关权利均受相应法律法规的保护。使用本项目应遵守相关法律法规和许可证的要求。
//
// 本项目主要遵循 MIT 许可证和 Apache 许可证（版本 2.0）进行分发和使用。许可证位于源代码树根目录中的 LICENSE-MIT 和 LICENSE-APACHE 文件。
//
// 不得利用本项目从事危害国家安全、扰乱社会秩序、侵犯他人合法权益等法律法规禁止的活动！任何基于本项目二次开发而产生的一切法律纠纷和责任，我们不承担任何责任！

namespace Admin.NET.Core;

/// <summary>
/// 数据库配置选项
/// </summary>
public sealed class DbConnectionOptions : IConfigurableOptions<DbConnectionOptions>
{
    /// <summary>
    /// 启用控制台打印SQL
    /// </summary>
    public bool EnableConsoleSql { get; set; }

    /// <summary>
    /// 超级管理员是否忽略逻辑删除过滤器
    /// </summary>
    public bool SuperAdminIgnoreIDeletedFilter { get; set; }

    /// <summary>
    /// 数据库集合
    /// </summary>
    public List<DbConnectionConfig> ConnectionConfigs { get; set; }

    /// <summary>遍历 DbConnectionOptions 当前数据并执行 Post Configure 转换，生成调用方需要的结果集合。</summary>
    /// <param name="options">控制本次处理行为的配置选项。</param>
    /// <param name="configuration">控制本次调用行为、超时或展示方式的配置选项。</param>
    public void PostConfigure(DbConnectionOptions options, IConfiguration configuration)
    {
        ApplyReportCenterDatabaseSecret(options);
        EnsureReportCenterUsesSupportedDatabase(options);
        ApplyReportCenterOneTimeInitialization(options);

        foreach (var dbConfig in options.ConnectionConfigs)
        {
            if (dbConfig.ConfigId == null || string.IsNullOrWhiteSpace(dbConfig.ConfigId.ToString()))
                dbConfig.ConfigId = SqlSugarConst.MainConfigId;
        }
    }

    /// <summary>校验报表中心主库类型是否在受支持白名单内；白名单外的 DbType 直接拒绝启动，避免错误配置静默连库。</summary>
    /// <param name="options">控制本次处理行为的配置选项。</param>
    private static void EnsureReportCenterUsesSupportedDatabase(DbConnectionOptions options)
    {
        var mainConfig = options.ConnectionConfigs?.FirstOrDefault();
        if (mainConfig == null)
        {
            throw new InvalidOperationException("报表中心未配置主数据库，无法启动。");
        }

        // 主库白名单当前只开放 SqlServer、Oracle、MySql 三种；其余类型（含 SQLite）在启动阶段即失败，防止半支持的库类型带病运行。
        var supportedDatabaseTypes = new[] { SqlSugar.DbType.SqlServer, SqlSugar.DbType.Oracle, SqlSugar.DbType.MySql };
        if (!supportedDatabaseTypes.Contains(mainConfig.DbType))
        {
            throw new InvalidOperationException(
                $"报表中心运行库当前仅支持 SQL Server、Oracle、MySQL 三种数据库类型，配置的 DbType 为 {mainConfig.DbType}，已拒绝启动。");
        }
    }

    /// <summary>执行 DbConnectionOptions 的 Apply Report Center Database Secret 核心流程，并保持错误和结果语义稳定。</summary>
    /// <param name="options">控制本次处理行为的配置选项。</param>
    private static void ApplyReportCenterDatabaseSecret(DbConnectionOptions options)
    {
        var mainConfig = options.ConnectionConfigs?.FirstOrDefault();
        if (mainConfig == null)
        {
            return;
        }

        var connectionString = Environment.GetEnvironmentVariable("HD_REPORT_CENTER_DB_CONNECTION_STRING");
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            mainConfig.ConnectionString = connectionString;
            return;
        }

        var password = Environment.GetEnvironmentVariable("HD_REPORT_CENTER_DB_PASSWORD");
        if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(mainConfig.ConnectionString))
        {
            return;
        }

        var connectionStringBuilder = new System.Data.Common.DbConnectionStringBuilder
        {
            ConnectionString = mainConfig.ConnectionString
        };
        connectionStringBuilder["Password"] = password;
        mainConfig.ConnectionString = connectionStringBuilder.ConnectionString;
    }

    /// <summary>
    /// 在一次性建库工具启动的子进程中开启建表和种子初始化。
    /// 不开启建库：数据库由外层脚本以指定排序规则创建，并负责已存在保护。
    /// </summary>
    private static void ApplyReportCenterOneTimeInitialization(DbConnectionOptions options)
    {
        var initialize = Environment.GetEnvironmentVariable("HD_REPORT_CENTER_DB_INITIALIZE");
        if (!bool.TryParse(initialize, out var shouldInitialize) || !shouldInitialize)
        {
            return;
        }

        var mainConfig = options.ConnectionConfigs?.FirstOrDefault();
        if (mainConfig == null)
        {
            return;
        }

        mainConfig.DbSettings.EnableInitDb = false;
        mainConfig.TableSettings.EnableInitTable = true;
        mainConfig.SeedSettings.EnableInitSeed = true;
    }
}

/// <summary>
/// 数据库连接配置
/// </summary>
public sealed class DbConnectionConfig : ConnectionConfig
{
    /// <summary>
    /// 数据库名称
    /// </summary>
    public string DbNickName { get; set; }

    /// <summary>
    /// 数据库配置
    /// </summary>
    public DbSettings DbSettings { get; set; }

    /// <summary>
    /// 表配置
    /// </summary>
    public TableSettings TableSettings { get; set; }

    /// <summary>
    /// 种子配置
    /// </summary>
    public SeedSettings SeedSettings { get; set; }

    /// <summary>
    /// 隔离方式
    /// </summary>
    public TenantTypeEnum TenantType { get; set; } = TenantTypeEnum.Id;

    /// <summary>
    /// 数据库存储目录（仅SqlServer支持指定目录创建）
    /// </summary>
    public string DatabaseDirectory { get; set; }
}

/// <summary>
/// 数据库配置
/// </summary>
public sealed class DbSettings
{
    /// <summary>
    /// 启用库表初始化
    /// </summary>
    public bool EnableInitDb { get; set; }

    /// <summary>
    /// 启用视图初始化
    /// </summary>
    public bool EnableInitView { get; set; }

    /// <summary>
    /// 启用库表差异日志
    /// </summary>
    public bool EnableDiffLog { get; set; }

    /// <summary>
    /// 启用驼峰转下划线
    /// </summary>
    public bool EnableUnderLine { get; set; }

    /// <summary>
    /// 启用数据库连接串加密策略
    /// </summary>
    public bool EnableConnStringEncrypt { get; set; }
}

/// <summary>
/// 表配置
/// </summary>
public sealed class TableSettings
{
    /// <summary>
    /// 启用表初始化
    /// </summary>
    public bool EnableInitTable { get; set; }

    /// <summary>
    /// 启用表增量更新
    /// </summary>
    public bool EnableIncreTable { get; set; }
}

/// <summary>
/// 种子配置
/// </summary>
public sealed class SeedSettings
{
    /// <summary>
    /// 启用种子初始化
    /// </summary>
    public bool EnableInitSeed { get; set; }

    /// <summary>
    /// 启用种子增量更新
    /// </summary>
    public bool EnableIncreSeed { get; set; }
}
