// <copyright file="DatabaseBootstrapper.cs" company="hd-report-center">
// 数据库引导器：SqlServer 走“建库 + CodeFirst 子进程 + 幂等 T-SQL 升级”链路，Oracle/MySql 走
// 统一初始化链路（DBA 建库/建 schema 用户 + CodeFirst）；凭据只读环境变量，日志永不回显密码。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Data.SqlClient;
    using System.Data.Common;
    using System.IO;
    using System.Reflection;
    using System.Text.RegularExpressions;

    /// <summary>
    /// 数据库初始化子系统：覆盖 Deploy-ReportCenterIis.ps1 的 Invoke-DatabaseInitialization、
    /// Initialize-ReportCenterSqlServer.ps1 与 Initialize-ReportCenterDatabase.ps1 三个层面的语义——
    /// 已存在保护、空库续跑、已初始化跳过、CodeFirst 引导轮询与 Apply-*Schema 幂等升级。
    /// </summary>
    public sealed class DatabaseBootstrapper
    {
        /// <summary>SqlServer 建库排序规则默认值，与初始化脚本默认一致。</summary>
        private const string SqlServerCollation = "Chinese_PRC_CI_AS";

        /// <summary>MySQL 建库字符集与排序规则默认值，与统一初始化脚本一致。</summary>
        private const string MySqlCharset = "utf8mb4";

        /// <summary>MySQL 排序规则。</summary>
        private const string MySqlCollation = "utf8mb4_general_ci";

        /// <summary>Oracle 新 schema 用户的默认表空间。</summary>
        private const string OracleDefaultTablespace = "USERS";

        /// <summary>CodeFirst 轮询超时秒数，与初始化脚本默认值一致。</summary>
        private const int InitializationTimeoutSeconds = 300;

        /// <summary>安全标识符白名单：库名/用户名/排序规则拼进 DDL 前必须先通过校验。</summary>
        private static readonly Regex SafeSqlIdentifierPattern = new Regex("^[A-Za-z0-9_]+$", RegexOptions.Compiled);

        /// <summary>Oracle 主机/服务名白名单：EZConnect 数据源片段允许点分域名形式。</summary>
        private static readonly Regex SafeNetworkEndpointPattern = new Regex("^[A-Za-z0-9._-]+$", RegexOptions.Compiled);

        /// <summary>统一初始化的状态机结果：新建、空库续跑或已初始化跳过。</summary>
        private enum InitializationState
        {
            /// <summary>本次新建了库或 schema 用户。</summary>
            Created,

            /// <summary>库/用户已存在但零用户表，按续跑语义进入 CodeFirst。</summary>
            Resume,

            /// <summary>目标库已初始化（有用户表），按跳过语义直接成功返回。</summary>
            Skipped
        }

        /// <summary>
        /// 数据库初始化总入口：按 DbType 分派 SqlServer 链路或 Oracle/MySql 统一链路；
        /// 调用方需已通过凭据预检（HD_REPORT_CENTER_DB_PASSWORD 就位）。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="log">部署日志回调。</param>
        public void Initialize(DeploymentOptions options, Action<string> log)
        {
            if (options.DbType == ReportDatabaseType.SqlServer)
            {
                this.InitializeSqlServer(options, log);
                return;
            }

            this.InitializeUnified(options, log);
        }

        /// <summary>
        /// SqlServer 链路：目标库不存在才建库 + CodeFirst（已存在保护由前置存在性检查承担），
        /// 随后两个 Apply-*Schema 幂等升级脚本每次部署都执行（全量存在即跳过）。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="log">部署日志回调。</param>
        private void InitializeSqlServer(DeploymentOptions options, Action<string> log)
        {
            // 阶段一：校验标识符与凭据、解析入口 dll——任何缺失都在触碰数据库前失败。
            var password = GetRequiredPassword();
            AssertSafeSqlIdentifier(options.DbName, "数据库名");
            AssertSafeSqlIdentifier(SqlServerCollation, "排序规则");
            var appDllPath = ResolveAppDllPath(options);

            // 阶段二：首次建库只执行一次；库里已有目标库时跳过，让既有“已存在保护”不被触发。
            var appKeyword = ProductProfile.Current.DeployKeyword;
            var masterConnectionString = BuildSqlServerConnectionString(options.DbServer, options.DbPort, "master", options.DbUser, password, appKeyword + "-bootstrap");
            var targetConnectionString = BuildSqlServerConnectionString(options.DbServer, options.DbPort, options.DbName, options.DbUser, password, appKeyword + "-bootstrap");
            var databaseExists = TestTargetDatabaseExists(masterConnectionString, options.DbName);
            if (databaseExists)
            {
                log("==> 数据库 " + options.DbName + " 已存在，跳过 Initialize-ReportCenterSqlServer。");
            }
            else
            {
                log("==> 初始化数据库 " + options.DbName + "（建库 + 表结构 + 种子）");
                this.CreateSqlServerDatabase(masterConnectionString, targetConnectionString, options.DbName, log);
                new CodeFirstBootstrap().Run(
                    new CodeFirstBootstrap.DialectContext
                    {
                        DbType = ReportDatabaseType.SqlServer,
                        TargetConnectionString = targetConnectionString
                    },
                    appDllPath,
                    new[] { password },
                    InitializationTimeoutSeconds,
                    log);
            }

            // 阶段三：结构升级脚本自身幂等（全量存在即跳过），可以每次部署重复执行；
            // 仅报表中心档案执行（合理用药档案由后端维护模式一次性建满基线，无升级脚本链）。
            if (ProductProfile.Current.HasReportSchemaChain)
            {
                log("==> 应用报表配置表结构（Apply-ReportConfigurationSchema）");
                this.ApplyReportConfigurationSchema(options, password, log);
                log("==> 应用可复用数据资产表结构（Apply-ReusableDataAssetSchema）");
                this.ApplyReusableDataAssetSchema(options, password, log);
            }
        }

        /// <summary>
        /// Oracle/MySql 统一链路：加载后端产物目录内的 ADO.NET 驱动，建库/建 schema 用户后进入
        /// CodeFirst 引导；部署链恒带“空库续跑 + 已初始化跳过”语义，重复执行安全。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="log">部署日志回调。</param>
        private void InitializeUnified(DeploymentOptions options, Action<string> log)
        {
            // 阶段一：凭据校验。主库密码与 Oracle 管理员密码都只允许来自环境变量，缺失立即失败。
            var password = GetRequiredPassword();
            var sanitizePasswords = new List<string> { password };
            string oracleAdminPassword = null;
            if (options.DbType == ReportDatabaseType.Oracle)
            {
                // Oracle 管理员密码变量名取产品档案；档案未启用 Oracle（合理用药 v1）时提前拦截。
                var oracleAdminVariable = ProductProfile.Current.OracleAdminPasswordVariable;
                if (string.IsNullOrEmpty(oracleAdminVariable))
                {
                    throw new InvalidOperationException("当前产品档案不支持 Oracle 初始化（仅支持 SqlServer）。");
                }

                oracleAdminPassword = Environment.GetEnvironmentVariable(oracleAdminVariable);
                if (string.IsNullOrWhiteSpace(oracleAdminPassword))
                {
                    throw new InvalidOperationException("未设置 " + oracleAdminVariable + "，Oracle 建 schema 用户无法继续。");
                }

                sanitizePasswords.Add(oracleAdminPassword);
            }

            // 阶段二：按方言校验标识符，任何非法输入都在触碰数据库前失败。
            var appDllPath = ResolveAppDllPath(options);
            Type providerConnectionType;
            if (options.DbType == ReportDatabaseType.MySql)
            {
                AssertSafeSqlIdentifier(options.DbName, "数据库名");
                AssertSafeSqlIdentifier(MySqlCollation, "MySQL 排序规则");
                AssertSafeSqlIdentifier(MySqlCharset, "MySQL 字符集");
                providerConnectionType = LoadProviderConnectionType(options.DbType, Path.GetDirectoryName(appDllPath));
            }
            else
            {
                AssertSafeNetworkEndpoint(options.OracleHostName, "Oracle 主机名");
                AssertSafeNetworkEndpoint(options.ServiceName, "Oracle 服务名");
                AssertSafeSqlIdentifier(options.OracleAdminUser, "Oracle 管理员用户名", 30);
                AssertSafeSqlIdentifier(options.OracleNewUser, "Oracle 新用户名", 30);
                AssertSafeSqlIdentifier(OracleDefaultTablespace, "Oracle 表空间名", 30);
                providerConnectionType = LoadProviderConnectionType(options.DbType, Path.GetDirectoryName(appDllPath));
            }

            // 阶段三：建库或建 schema 用户（带已存在保护）；返回 Skipped 时整体视为成功。
            log("==> 初始化数据库（" + options.DbType + "）：统一脚本负责建库/建用户 + 表结构 + 种子");
            InitializationState state;
            if (options.DbType == ReportDatabaseType.MySql)
            {
                state = this.InitializeMySqlDatabase(options, providerConnectionType, password, log);
            }
            else
            {
                state = this.InitializeOracleUserSchema(options, providerConnectionType, password, oracleAdminPassword, log);
            }

            if (state == InitializationState.Skipped)
            {
                log("目标库已初始化，跳过本次初始化流程。");
                return;
            }

            // 阶段四：CodeFirst 建表 + 种子 + 轮询验证；成功或抛错都由引导器负责清理子进程。
            new CodeFirstBootstrap().Run(
                new CodeFirstBootstrap.DialectContext
                {
                    DbType = options.DbType,
                    TargetConnectionString = BuildUnifiedTargetConnectionString(options, password),
                    SchemaName = options.DbName,
                    ProviderConnectionType = providerConnectionType
                },
                appDllPath,
                sanitizePasswords.ToArray(),
                InitializationTimeoutSeconds,
                log);
        }

        /// <summary>
        /// 构建部署后 IIS 后端进程运行时使用的完整连接串（按 DbType 分派 SqlServer/MySql/Oracle 形态）：
        /// 包内 Database.json 是开发环境占位值，后端只能靠该连接串连到表单指定的库——2026-11-17 现场教训：
        /// 缺此串时后端拿 sa 密码连 Database.json 里的开发库，启动卡死、接口无响应。连接串内含密码，
        /// 日志与异常侧一律不得回显。
        /// </summary>
        /// <param name="options">部署参数（表单校验后的数据库段）。</param>
        /// <param name="password">登录密码（进程环境变量来源）。</param>
        /// <returns>完整连接串。</returns>
        internal static string BuildRuntimeConnectionString(DeploymentOptions options, string password)
        {
            // SqlServer 走表单服务器/端口/库名/账号拼装；Oracle/MySql 复用统一链路的连接串形态。
            if (options.DbType == ReportDatabaseType.SqlServer)
            {
                return BuildSqlServerConnectionString(
                    options.DbServer, options.DbPort, options.DbName, options.DbUser, password, ProductProfile.Current.DeployKeyword + "-runtime");
            }

            return BuildUnifiedTargetConnectionString(options, password);
        }

        /// <summary>
        /// 环境检测用 SqlServer 连接预检：以短超时真实连接 master，成功返回 null；失败返回按错误类别
        /// 归类、可直接照做的处置指引（端口无监听/找不到实例/登录失败/库不存在/超时），未识别错误回落原话。
        /// </summary>
        /// <param name="server">数据库服务器地址。</param>
        /// <param name="port">数据库端口。</param>
        /// <param name="user">登录账号。</param>
        /// <param name="password">登录密码。</param>
        /// <returns>失败时的分类指引文本；连接正常返回 null。</returns>
        internal static string ProbeSqlServerConnection(string server, int port, string user, string password)
        {
            // 阶段一：按表单参数构建短超时连接串（5 秒内定论，环境检测在 UI 线程执行不宜久等）。
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = server + "," + port,
                InitialCatalog = "master",
                UserID = user,
                Password = password,
                Encrypt = false,
                TrustServerCertificate = true,
                ConnectTimeout = 5
            };

            // 阶段二：真实打开一次连接；Open 成功即代表端口监听、凭据有效，其余异常统一归类后返回。
            try
            {
                using (var connection = new SqlConnection(builder.ConnectionString))
                {
                    connection.Open();
                    return null;
                }
            }
            catch (SqlException ex)
            {
                var firstError = ex.Errors.Count > 0 ? ex.Errors[0].Number : ex.Number;
                return DescribeSqlServerConnectFailure(firstError, ex.Message);
            }
            catch (Exception ex)
            {
                return "连接失败：" + ex.Message;
            }
        }

        /// <summary>
        /// 按 SqlClient 错误号归类连接失败原因并给出可执行处置指引；错误号识别不了时按消息关键词兜底，
        /// 仍不命中则回落原始消息。指引与 2026-11-17 现场“本机 SQL 也连不上”的定案套路保持一致。
        /// </summary>
        /// <param name="errorNumber">SqlClient 首个错误的 Number。</param>
        /// <param name="rawMessage">原始异常消息（兜底与关键词匹配用）。</param>
        /// <returns>分类指引文本。</returns>
        internal static string DescribeSqlServerConnectFailure(int errorNumber, string rawMessage)
        {
            // 分类顺序按现场命中率排列：拒绝连接（端口/实例未监听）最常见，其次登录失败与超时。
            if (errorNumber == 10061 || (rawMessage != null && rawMessage.Contains("拒绝")))
            {
                return "端口上无进程监听（远程计算机拒绝连接）。请确认：①SQL 服务正在运行；②连接的是默认实例的固定 TCP 端口"
                    + "——命名实例（如 SQLEXPRESS）默认监听动态端口，需在 SQL Server 配置管理器把 TCP/IP 属性 IPAll 的 TCP 端口固定为该端口"
                    + "并重启 SQL 服务，本机连得上（共享内存）不代表 TCP 已通。";
            }

            if (errorNumber == -2 || errorNumber == 258 || (rawMessage != null && rawMessage.Contains("超时")))
            {
                return "连接超时：目标主机不可达或防火墙拦截；请核对服务器地址、网络可达性与防火墙放行。";
            }

            if (errorNumber == 18456)
            {
                return "登录失败：账号或密码错误（SQL 混合模式未启用、账号被禁用也会如此）；请用 SSMS 以同账号验证。";
            }

            if (errorNumber == 4060)
            {
                return "账号可连但目标库不存在——首次部署会自动建库，此告警可忽略。";
            }

            if (errorNumber == 2 || errorNumber == 53 || (rawMessage != null && rawMessage.Contains("未找到")))
            {
                return "找不到服务器或实例：请核对地址拼写；命名实例需写 主机名\\实例名 或改用固定端口。";
            }

            return "连接失败：" + (rawMessage ?? ("错误号 " + errorNumber));
        }

        /// <summary>
        /// 构建 Oracle/MySql 统一链路的目标库连接串：MySql 附带默认 schema，Oracle 以 schema 用户连接。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="password">schema 用户密码。</param>
        /// <returns>目标库连接串。</returns>
        internal static string BuildUnifiedTargetConnectionString(DeploymentOptions options, string password)
        {
            if (options.DbType == ReportDatabaseType.MySql)
            {
                // 通用连接串构造器对含分号密码自动加引号；MySqlConnector 按键名原样解析。
                var builder = new DbConnectionStringBuilder();
                builder["Server"] = options.DbServer;
                builder["Port"] = options.DbPort;
                builder["Uid"] = options.DbUser;
                builder["Pwd"] = password;
                builder["Charset"] = MySqlCharset;
                builder["ConnectionTimeout"] = 15;
                builder["Database"] = options.DbName;
                return builder.ConnectionString;
            }

            // ODP.NET 托管驱动接受 host:port/service 形式的 EZConnect 数据源，无需 tnsnames.ora。
            var oracleBuilder = new DbConnectionStringBuilder();
            oracleBuilder["Data Source"] = options.OracleHostName + ":" + options.OraclePort + "/" + options.ServiceName;
            oracleBuilder["User Id"] = options.OracleNewUser.ToUpperInvariant();
            oracleBuilder["Password"] = password;
            oracleBuilder["Connection Timeout"] = 15;
            return oracleBuilder.ConnectionString;
        }

        /// <summary>
        /// MySQL 建库：查 information_schema 保护已存在库，必要时按 utf8mb4 建库；空库续跑、
        /// 已有表按 SkipIfExisting 跳过，其余拒绝覆盖。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="providerConnectionType">MySqlConnector 连接类型。</param>
        /// <param name="password">登录密码。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>初始化状态。</returns>
        private InitializationState InitializeMySqlDatabase(DeploymentOptions options, Type providerConnectionType, string password, Action<string> log)
        {
            // 阶段一：构造管理员连接（不带 schema）与目标连接（带 schema），后者仅用于表计数。
            var adminConnectionString = this.BuildMySqlConnectionString(options, password, null);
            var targetConnectionString = this.BuildMySqlConnectionString(options, password, options.DbName);

            // 阶段二：通过 information_schema 判断目标 schema 是否已存在，避免 CREATE DATABASE 直接撞错。
            var existingSchemaCount = ToLong(CodeFirstBootstrap.InvokeProviderScalar(
                adminConnectionString,
                "SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @SchemaName;",
                new[] { new KeyValuePair<string, object>("@SchemaName", options.DbName) },
                "@",
                providerConnectionType));
            if (existingSchemaCount > 0)
            {
                // 已存在：按该 schema 的用户表数量区分“已初始化可跳过”和“空库可续跑”，其余拒绝继续。
                var existingTableCount = ToLong(CodeFirstBootstrap.InvokeProviderScalar(
                    targetConnectionString,
                    "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @SchemaName;",
                    new[] { new KeyValuePair<string, object>("@SchemaName", options.DbName) },
                    "@",
                    providerConnectionType));
                if (existingTableCount > 0)
                {
                    log("目标库 " + options.DbName + " 已有 " + existingTableCount + " 张表，按 SkipIfExisting 跳过初始化。");
                    return InitializationState.Skipped;
                }

                log("目标库已存在且为空库，将续跑 Admin.NET 建表和种子初始化。");
                return InitializationState.Resume;
            }

            // 阶段三：建库并固定字符集与排序规则；库名已通过安全标识符校验，反引号包裹防保留字冲突。
            log("正在创建 MySQL 数据库 " + options.DbName + "（" + MySqlCharset + " / " + MySqlCollation + "）...");
            var createStatement = "CREATE DATABASE `" + options.DbName + "` CHARACTER SET " + MySqlCharset + " COLLATE " + MySqlCollation + ";";
            CodeFirstBootstrap.InvokeProviderNonQuery(adminConnectionString, createStatement, providerConnectionType);
            return InitializationState.Created;
        }

        /// <summary>构建 MySQL 连接串：管理员连接不带 schema，目标连接附带默认 schema。</summary>
        /// <param name="options">部署参数。</param>
        /// <param name="password">登录密码。</param>
        /// <param name="initialSchema">初始 schema，null 表示不附带。</param>
        /// <returns>MySQL 连接串。</returns>
        private string BuildMySqlConnectionString(DeploymentOptions options, string password, string initialSchema)
        {
            var builder = new DbConnectionStringBuilder();
            builder["Server"] = options.DbServer;
            builder["Port"] = options.DbPort;
            builder["Uid"] = options.DbUser;
            builder["Pwd"] = password;
            builder["Charset"] = MySqlCharset;
            builder["ConnectionTimeout"] = 15;
            if (!string.IsNullOrEmpty(initialSchema))
            {
                builder["Database"] = initialSchema;
            }

            return builder.ConnectionString;
        }

        /// <summary>
        /// Oracle 建 schema 用户：以管理员连接查 db_users/all_users 判断是否已存在，必要时建用户并
        /// 做最小授权（CodeFirst 只需要建表与连接）；空 schema 续跑、已有表跳过，其余拒绝覆盖。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="providerConnectionType">ODP.NET 连接类型。</param>
        /// <param name="password">schema 用户密码。</param>
        /// <param name="oracleAdminPassword">DBA 管理员密码（环境变量）。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>初始化状态。</returns>
        private InitializationState InitializeOracleUserSchema(
            DeploymentOptions options,
            Type providerConnectionType,
            string password,
            string oracleAdminPassword,
            Action<string> log)
        {
            // 阶段一：Oracle 用户名统一大写存储：校验按原值，创建与连接按大写，避免引号保留小写带来连接歧义。
            var targetUser = options.OracleNewUser.ToUpperInvariant();
            var adminConnectionString = this.BuildOracleConnectionString(options, oracleAdminPassword, options.OracleAdminUser.ToUpperInvariant());
            var targetConnectionString = this.BuildOracleConnectionString(options, password, targetUser);

            // 阶段二：以管理员身份查 db_users/all_users 判断 schema 用户是否已存在。
            if (this.TestOracleUserExists(adminConnectionString, targetUser, providerConnectionType))
            {
                // 已存在：以新用户连接统计 user_tables，区分“已初始化可跳过”和“空 schema 可续跑”。
                var existingTableCount = ToLong(CodeFirstBootstrap.InvokeProviderScalar(
                    targetConnectionString,
                    "SELECT COUNT(*) FROM user_tables",
                    null,
                    ":",
                    providerConnectionType));
                if (existingTableCount > 0)
                {
                    log("Oracle 用户 " + targetUser + " 已存在且拥有 " + existingTableCount + " 张表，按 SkipIfExisting 跳过初始化。");
                    return InitializationState.Skipped;
                }

                log("Oracle 用户已存在且 schema 为空，将续跑 Admin.NET 建表和种子初始化。");
                return InitializationState.Resume;
            }

            // 阶段三：创建 schema 用户。密码可能含特殊字符，用双引号包裹并把内部双引号转义为两个双引号。
            log("正在创建 Oracle 用户 " + targetUser + "（默认表空间 " + OracleDefaultTablespace + "）...");
            var escapedPassword = password.Replace("\"", "\"\"");
            var createUserStatement = "CREATE USER \"" + targetUser + "\" IDENTIFIED BY \"" + escapedPassword + "\"" +
                " DEFAULT TABLESPACE \"" + OracleDefaultTablespace + "\" QUOTA UNLIMITED ON \"" + OracleDefaultTablespace + "\"";
            CodeFirstBootstrap.InvokeProviderNonQuery(adminConnectionString, createUserStatement, providerConnectionType);

            // 阶段四：最小授权。CodeFirst 只需要建表与连接；序列/视图由应用层雪花 ID 与配置开关规避。
            var grantStatement = "GRANT CREATE SESSION, CREATE TABLE TO \"" + targetUser + "\"";
            CodeFirstBootstrap.InvokeProviderNonQuery(adminConnectionString, grantStatement, providerConnectionType);
            return InitializationState.Created;
        }

        /// <summary>构建 Oracle 连接串：EZConnect 数据源加用户凭据，密码交给通用构造器转义。</summary>
        /// <param name="options">部署参数。</param>
        /// <param name="password">对应账号的密码。</param>
        /// <param name="user">连接用户名（管理员或 schema 用户）。</param>
        /// <returns>Oracle 连接串。</returns>
        private string BuildOracleConnectionString(DeploymentOptions options, string password, string user)
        {
            var builder = new DbConnectionStringBuilder();
            builder["Data Source"] = options.OracleHostName + ":" + options.OraclePort + "/" + options.ServiceName;
            builder["User Id"] = user;
            builder["Password"] = password;
            builder["Connection Timeout"] = 15;
            return builder.ConnectionString;
        }

        /// <summary>
        /// 判断 Oracle schema 用户是否已存在：优先查 Oracle 23ai 的 db_users 视图，ORA-00942 说明
        /// 实例是旧版本，回退 all_users 重查；其他错误原样抛出。
        /// </summary>
        /// <param name="adminConnectionString">管理员连接串。</param>
        /// <param name="targetUser">目标用户名（大写）。</param>
        /// <param name="providerConnectionType">ODP.NET 连接类型。</param>
        /// <returns>true 表示用户已存在。</returns>
        private bool TestOracleUserExists(string adminConnectionString, string targetUser, Type providerConnectionType)
        {
            // 优先走 Oracle 23ai 的 db_users 视图；ORA-00942（视图不存在）回退 all_users。
            try
            {
                var userCount = ToLong(CodeFirstBootstrap.InvokeProviderScalar(
                    adminConnectionString,
                    "SELECT COUNT(*) FROM db_users WHERE username = :UserName",
                    new[] { new KeyValuePair<string, object>("UserName", targetUser) },
                    ":",
                    providerConnectionType));
                return userCount > 0;
            }
            catch (Exception ex)
            {
                if (!ex.Message.Contains("ORA-00942"))
                {
                    throw;
                }
            }

            var legacyUserCount = ToLong(CodeFirstBootstrap.InvokeProviderScalar(
                adminConnectionString,
                "SELECT COUNT(*) FROM all_users WHERE username = :UserName",
                new[] { new KeyValuePair<string, object>("UserName", targetUser) },
                ":",
                providerConnectionType));
            return legacyUserCount > 0;
        }

        /// <summary>
        /// 从后端产物目录反射加载 MySQL/Oracle 驱动程序集并取连接类型；驱动 dll 与入口 dll 同目录，
        /// 缺失说明后端尚未编译。net48 进程加载 .NET 6+ 目标驱动失败时给出可操作的替代指引。
        /// </summary>
        /// <param name="dbType">主库类型。</param>
        /// <param name="appDllDirectory">入口 dll 所在目录。</param>
        /// <returns>驱动连接类型。</returns>
        private static Type LoadProviderConnectionType(ReportDatabaseType dbType, string appDllDirectory)
        {
            // 阶段一：定位驱动 dll，缺失按脚本口径直接失败并给出补产物指引。
            var driverFileName = dbType == ReportDatabaseType.MySql ? "MySqlConnector.dll" : "Oracle.ManagedDataAccess.dll";
            var driverPath = Path.Combine(appDllDirectory, driverFileName);
            if (!File.Exists(driverPath))
            {
                throw new FileNotFoundException("未在后端产物目录找到驱动 " + driverFileName + "，请先执行 dotnet build -c Release 生成后端产物后重试：" + driverPath);
            }

            // 阶段二：LoadFrom 加载驱动。驱动面向 .NET 6+，net48 安装器进程无法加载时明确指引用 PowerShell 备选链路。
            Assembly driverAssembly;
            try
            {
                driverAssembly = Assembly.LoadFrom(driverPath);
            }
            catch (Exception ex) when (ex is BadImageFormatException || ex is FileLoadException)
            {
                throw new InvalidOperationException(
                    "安装器进程（.NET Framework 4.8）无法加载面向 .NET 6+ 的驱动 " + driverFileName +
                    "。Oracle/MySql 首次初始化请改用包内 PowerShell 备选链路（pwsh 7 运行 start-deploy.ps1），" +
                    "或先手工建库/建用户并勾选“跳过数据库初始化”。原始错误：" + ex.Message,
                    ex);
            }

            // 阶段三：取连接类型，缺失视为驱动包异常直接失败。
            var connectionTypeName = dbType == ReportDatabaseType.MySql
                ? "MySqlConnector.MySqlConnection"
                : "Oracle.ManagedDataAccess.Client.OracleConnection";
            return driverAssembly.GetType(connectionTypeName, true);
        }

        /// <summary>
        /// SqlServer 建库（仅目标库不存在时调用）：先查 DB_ID 双重确认存在性，再建库并回查排序规则，
        /// 防止服务器默认排序规则漂移。
        /// </summary>
        /// <param name="masterConnectionString">master 库连接串。</param>
        /// <param name="targetConnectionString">目标库连接串。</param>
        /// <param name="databaseName">目标库名。</param>
        /// <param name="log">部署日志回调。</param>
        private void CreateSqlServerDatabase(string masterConnectionString, string targetConnectionString, string databaseName, Action<string> log)
        {
            // 阶段一：master 库做存在性保护；本链路只用于首次初始化，不会覆盖或改造已存在的库。
            var existingDatabaseId = InvokeSqlServerScalar(
                masterConnectionString,
                "SELECT DB_ID(@DatabaseName);",
                new SqlParameter("@DatabaseName", databaseName));
            if (existingDatabaseId != null)
            {
                throw new InvalidOperationException("目标数据库 " + databaseName + " 已存在，为避免覆盖数据已拒绝继续。");
            }

            // 阶段二：建库并显式指定排序规则，随后回查，防止服务器默认排序规则漂移。
            log("正在创建数据库 " + databaseName + "（" + SqlServerCollation + "）...");
            InvokeSqlServerNonQuery(masterConnectionString, "CREATE DATABASE [" + databaseName + "] COLLATE " + SqlServerCollation + ";");
            var actualCollation = InvokeSqlServerScalar(
                masterConnectionString,
                "SELECT collation_name FROM sys.databases WHERE name = @DatabaseName;",
                new SqlParameter("@DatabaseName", databaseName));
            if (!string.Equals(Convert.ToString(actualCollation), SqlServerCollation, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("数据库已创建，但排序规则为 " + actualCollation + "，与要求的 " + SqlServerCollation + " 不一致。");
            }
        }

        /// <summary>
        /// 应用报表配置表结构（Apply-ReportConfigurationSchema 语义）：4 表齐全且必需列完整即跳过；
        /// 半成品结构拒绝补齐；缺失时在事务内一次性建 4 张表并校验后提交。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="password">登录密码（只用于构造连接串，不落日志）。</param>
        /// <param name="log">部署日志回调。</param>
        private void ApplyReportConfigurationSchema(DeploymentOptions options, string password, Action<string> log)
        {
            // 阶段一：建立目标库连接并核对实际连接库，防止连接串推导错误打错库。
            var connectionString = BuildSqlServerConnectionString(
                options.DbServer, options.DbPort, options.DbName, options.DbUser, password, ProductProfile.Current.DeployKeyword + "-configuration-schema");
            using (var connection = new SqlConnection(connectionString))
            {
                connection.Open();
                if (connection.Database != options.DbName)
                {
                    throw new InvalidOperationException("实际连接数据库为 " + connection.Database + "，与目标数据库 " + options.DbName + " 不一致。");
                }

                // 阶段二：盘点 4 张配置表现状；半成品（部分存在）直接拒绝，交给人工处理。
                var targetTableCount = 4;
                var existingTables = new List<string>();
                using (var reader = new SqlCommand(SqlSchemaScripts.ConfigurationTableCheck, connection).ExecuteReader())
                {
                    while (reader.Read())
                    {
                        existingTables.Add(reader.GetString(0));
                    }
                }

                if (existingTables.Count > 0 && existingTables.Count < targetTableCount)
                {
                    throw new InvalidOperationException(
                        "配置表只存在 " + existingTables.Count + " 张（" + string.Join(", ", existingTables.ToArray()) + "），拒绝自动补齐半成品结构。");
                }

                // 阶段三：4 表齐全时校验必需列数量（51），完整即幂等跳过；不完整拒绝继续。
                if (existingTables.Count == targetTableCount)
                {
                    var requiredColumnCount = 51;
                    var actualColumnCount = ToLong(new SqlCommand(SqlSchemaScripts.ConfigurationSchemaCheck, connection).ExecuteScalar());
                    if (actualColumnCount != requiredColumnCount)
                    {
                        throw new InvalidOperationException(
                            "4 张配置表已存在，但必需列仅匹配 " + actualColumnCount + "/" + requiredColumnCount + "，拒绝继续。");
                    }

                    log("4 张报表配置表已存在且必需列完整，本次未修改数据库。");
                    return;
                }

                // 阶段四：事务内一次性建表并校验，失败回滚，保证不留下半成品结构。
                var transaction = connection.BeginTransaction();
                try
                {
                    var command = new SqlCommand(SqlSchemaScripts.ConfigurationCreateTables, connection, transaction);
                    command.CommandTimeout = 120;
                    command.ExecuteNonQuery();

                    var verify = new SqlCommand(SqlSchemaScripts.ConfigurationVerifyCreated, connection, transaction);
                    if (ToLong(verify.ExecuteScalar()) != targetTableCount)
                    {
                        throw new InvalidOperationException("事务内校验未找到全部 4 张配置表。");
                    }

                    transaction.Commit();
                    log("已在目标库中事务创建 4 张报表配置表；现有表和数据均未修改。");
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
                finally
                {
                    transaction.Dispose();
                }
            }
        }

        /// <summary>
        /// 应用可复用数据资产表结构（Apply-ReusableDataAssetSchema 语义）：前置保护批次校验旧模型
        /// 可迁移，已升级且引用完整即跳过，否则在事务内执行结构升级批次。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="password">登录密码（只用于构造连接串，不落日志）。</param>
        /// <param name="log">部署日志回调。</param>
        private void ApplyReusableDataAssetSchema(DeploymentOptions options, string password, Action<string> log)
        {
            // 阶段一：建立目标库连接并核对实际连接库；前置 THROW 的报错文案会经 SqlException 原样上抛。
            var connectionString = BuildSqlServerConnectionString(
                options.DbServer, options.DbPort, options.DbName, options.DbUser, password, ProductProfile.Current.DeployKeyword + "-reusable-data-assets");
            using (var connection = new SqlConnection(connectionString))
            {
                connection.Open();
                if (connection.Database != options.DbName)
                {
                    throw new InvalidOperationException("实际连接数据库为 " + connection.Database + "，与目标数据库 " + options.DbName + " 不一致。");
                }

                // 阶段二：前置保护批次——缺旧表、重复数据集编码、旧模型多数据集引用一律中止。
                new SqlCommand(SqlSchemaScripts.ReusablePreflight, connection).ExecuteNonQuery();

                // 阶段三：已升级结构判定；引用完整性校验通过即幂等跳过，不修改数据库。
                var alreadyUpgraded = ToLong(new SqlCommand(SqlSchemaScripts.ReusableAlreadyUpgradedCheck, connection).ExecuteScalar());
                if (alreadyUpgraded == 1)
                {
                    new SqlCommand(SqlSchemaScripts.ReusableUpgradedValidate, connection).ExecuteNonQuery();
                    log("全局数据资源结构已存在且引用完整，本次未修改数据库。");
                    return;
                }

                // 阶段四：事务内执行结构升级批次，失败回滚。
                var transaction = connection.BeginTransaction();
                try
                {
                    var command = new SqlCommand(SqlSchemaScripts.ReusableUpgradeBatch, connection, transaction);
                    command.CommandTimeout = 120;
                    command.ExecuteNonQuery();
                    transaction.Commit();
                    log("已完成全局数据源/数据集结构升级；现有报表已改为通过 DatasetCode 引用数据集。");
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
                finally
                {
                    transaction.Dispose();
                }
            }
        }

        /// <summary>判断目标数据库是否已存在：连接 master 而不是目标库，目标库可能尚未创建。</summary>
        /// <param name="masterConnectionString">master 库连接串。</param>
        /// <param name="databaseName">目标库名。</param>
        /// <returns>true 表示目标库已存在。</returns>
        private static bool TestTargetDatabaseExists(string masterConnectionString, string databaseName)
        {
            var count = ToLong(InvokeSqlServerScalar(
                masterConnectionString,
                "SELECT COUNT(*) FROM sys.databases WHERE name = @name;",
                new SqlParameter("@name", databaseName)));
            return count > 0;
        }

        /// <summary>构建 SqlServer 连接串：结构化构造器处理密码中的分号等特殊字符，恒关闭加密以兼容内网自签。</summary>
        /// <param name="server">服务器地址。</param>
        /// <param name="port">端口。</param>
        /// <param name="initialCatalog">初始目录（master 或目标库）。</param>
        /// <param name="user">登录账号。</param>
        /// <param name="password">登录密码。</param>
        /// <param name="applicationName">连接串 Application Name，便于在数据库侧区分流量来源。</param>
        /// <returns>连接串。</returns>
        internal static string BuildSqlServerConnectionString(
            string server, int port, string initialCatalog, string user, string password, string applicationName)
        {
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = server + "," + port,
                InitialCatalog = initialCatalog,
                UserID = user,
                Password = password,
                Encrypt = false,
                TrustServerCertificate = true,
                ConnectTimeout = 15,
                ApplicationName = applicationName
            };
            return builder.ConnectionString;
        }

        /// <summary>对 SQL Server 打开连接执行单值查询并返回标量结果（超时 60 秒，DBNull 归一为 null）。</summary>
        /// <param name="connectionString">连接串。</param>
        /// <param name="commandText">SQL 文本。</param>
        /// <param name="parameters">绑定参数。</param>
        /// <returns>标量结果。</returns>
        internal static object InvokeSqlServerScalar(string connectionString, string commandText, params SqlParameter[] parameters)
        {
            using (var connection = new SqlConnection(connectionString))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandTimeout = 60;
                    command.CommandText = commandText;
                    foreach (var parameter in parameters ?? new SqlParameter[0])
                    {
                        command.Parameters.Add(parameter);
                    }

                    var result = command.ExecuteScalar();
                    return result is DBNull ? null : result;
                }
            }
        }

        /// <summary>对 SQL Server 打开连接执行 DDL/DML 语句并丢弃返回值（超时 120 秒）。</summary>
        /// <param name="connectionString">连接串。</param>
        /// <param name="commandText">SQL 文本。</param>
        public static void InvokeSqlServerNonQuery(string connectionString, string commandText)
        {
            using (var connection = new SqlConnection(connectionString))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandTimeout = 120;
                    command.CommandText = commandText;
                    command.ExecuteNonQuery();
                }
            }
        }

        /// <summary>读取并校验主库密码环境变量：密码只允许来自环境变量，绝不接收命令行或配置文件明文。</summary>
        /// <returns>主库密码。</returns>
        internal static string GetRequiredPassword()
        {
            var password = Environment.GetEnvironmentVariable(MachineEnvironment.PasswordVariable);
            if (string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException(
                    "未设置 " + MachineEnvironment.PasswordVariable + "，数据库初始化拒绝在命令参数中接收明文密码。");
            }

            return password;
        }

        /// <summary>解析后端入口 dll 完整路径并确认存在：入口 dll 是子进程启动与驱动加载的共同前提。</summary>
        /// <param name="options">部署参数。</param>
        /// <returns>入口 dll 完整路径。</returns>
        private static string ResolveAppDllPath(DeploymentOptions options)
        {
            var appDllPath = Path.Combine(options.BackendPhysicalPath, "Admin.NET.Web.Entry.dll");
            if (!File.Exists(appDllPath))
            {
                throw new FileNotFoundException("后端入口程序集不存在：" + appDllPath);
            }

            return Path.GetFullPath(appDllPath);
        }

        /// <summary>校验 SQL 安全标识符（库名、用户名、排序规则）：只允许字母数字下划线，防 DDL 注入。</summary>
        /// <param name="value">待校验文本。</param>
        /// <param name="displayName">校验失败的展示名。</param>
        public static void AssertSafeSqlIdentifier(string value, string displayName)
        {
            if (!SafeSqlIdentifierPattern.IsMatch(value))
            {
                throw new InvalidOperationException(displayName + " 只能包含字母、数字和下划线。");
            }
        }

        /// <summary>校验 SQL 安全标识符并限制最大长度：Oracle 用户名/表空间名受 30 字符上限约束。</summary>
        /// <param name="value">待校验文本。</param>
        /// <param name="displayName">校验失败的展示名。</param>
        /// <param name="maxLength">最大长度。</param>
        public static void AssertSafeSqlIdentifier(string value, string displayName, int maxLength)
        {
            AssertSafeSqlIdentifier(value, displayName);
            if (value.Length > maxLength)
            {
                throw new InvalidOperationException(displayName + " 长度不能超过 " + maxLength + " 个字符。");
            }
        }

        /// <summary>校验 Oracle 主机名/服务名片段：允许点分域名形式，禁止注入字符。</summary>
        /// <param name="value">待校验文本。</param>
        /// <param name="displayName">校验失败的展示名。</param>
        private static void AssertSafeNetworkEndpoint(string value, string displayName)
        {
            if (!SafeNetworkEndpointPattern.IsMatch(value))
            {
                throw new InvalidOperationException(displayName + " 只能包含字母、数字、点、下划线和连字符。");
            }
        }

        /// <summary>把数据库标量结果安全转换为 long：null 记 0，其余按数据库类型转换。</summary>
        /// <param name="value">数据库标量。</param>
        /// <returns>long 数值。</returns>
        private static long ToLong(object value)
        {
            return value == null ? 0 : Convert.ToInt64(value);
        }
    }
}
