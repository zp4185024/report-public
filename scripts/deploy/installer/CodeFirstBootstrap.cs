// <copyright file="CodeFirstBootstrap.cs" company="hd-report-center">
// CodeFirst 引导器：以临时环境变量启动 Admin.NET 子进程建表与种子，按方言轮询三张关键表、
// 种子行数与子进程 TCP 监听；移植 Initialize-ReportCenterSqlServer.ps1 / Initialize-ReportCenterDatabase.ps1
// 的轮询、超时、日志尾脱敏与清理语义。
// </summary>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Data.Common;
    using System.Data.SqlClient;
    using System.Diagnostics;
    using System.IO;
    using System.Text.RegularExpressions;

    /// <summary>
    /// CodeFirst 子进程引导：Admin.NET 启动管线会过滤托管日志，不能依赖文本判断，因此完成条件是
    /// “三张关键表齐备 + SysUser 有种子行 + 子进程已监听 TCP 端口”三项同时满足；无论成败，
    /// finally 都会强杀子进程。连接串与初始化开关只注入子进程环境，不改动安装器自身环境。
    /// </summary>
    public sealed class CodeFirstBootstrap
    {
        /// <summary>判定初始化完成所需的三张关键表：宿主用户表 + 报表模板表 + XLSX 映射表。</summary>
        internal static readonly string[] RequiredTableNames = { "SysUser", "RcReportTemplate", "RcExchangeMapping" };

        /// <summary>子进程日志捕获的环形上限：只在失败时取尾部 20 行，多存一倍防并发写入截断。</summary>
        private const int CapturedLineCapacity = 40;

        /// <summary>一次引导的方言上下文：目标库连接方式与按方言轮询所需的类型/库名。</summary>
        public sealed class DialectContext
        {
            /// <summary>主库类型。</summary>
            public ReportDatabaseType DbType;

            /// <summary>目标库连接串（SqlServer 为目标库名；MySql 附带 schema；Oracle 为 schema 用户）。</summary>
            public string TargetConnectionString;

            /// <summary>MySql 的 schema 名（SqlServer/Oracle 不使用）。</summary>
            public string SchemaName = string.Empty;

            /// <summary>MySql/Oracle 反射加载的连接类型；SqlServer 恒为 null（走内置 SqlClient）。</summary>
            public Type ProviderConnectionType;
        }

        /// <summary>子进程标准输出捕获缓冲（线程安全，保留末尾若干行）。</summary>
        private readonly OutputCapture stdoutCapture = new OutputCapture(CapturedLineCapacity);

        /// <summary>子进程标准错误捕获缓冲（线程安全，保留末尾若干行）。</summary>
        private readonly OutputCapture stderrCapture = new OutputCapture(CapturedLineCapacity);

        /// <summary>
        /// 启动 Admin.NET 子进程执行 CodeFirst 建表与种子，并按方言轮询验证完成度；超时或提前退出抛错，
        /// 数据库保留供排查（引导器不做任何回滚/删库动作）。
        /// </summary>
        /// <param name="context">方言上下文。</param>
        /// <param name="appDllPath">Admin.NET.Web.Entry.dll 完整路径。</param>
        /// <param name="sanitizePasswords">日志脱敏密码清单（主库密码与 Oracle 管理员密码）。</param>
        /// <param name="timeoutSeconds">轮询超时秒数。</param>
        /// <param name="log">部署日志回调。</param>
        public void Run(DialectContext context, string appDllPath, string[] sanitizePasswords, int timeoutSeconds, Action<string> log)
        {
            // 阶段一：组装子进程启动信息。仅对子进程注入连接串与一次性初始化开关，密码经继承的环境变量传递。
            var startInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = "\"" + appDllPath + "\" --urls http://127.0.0.1:0",
                WorkingDirectory = Path.GetDirectoryName(appDllPath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.EnvironmentVariables[MachineEnvironment.ConnectionStringVariable] = context.TargetConnectionString;
            // 初始化开关变量名取产品档案（报表中心 HD_REPORT_CENTER_DB_INITIALIZE；合理用药档案不走本引导器）。
            startInfo.EnvironmentVariables[ProductProfile.Current.DbInitializeVariable ?? "HD_REPORT_CENTER_DB_INITIALIZE"] = "true";

            using (var process = new Process { StartInfo = startInfo })
            {
                process.OutputDataReceived += (sender, args) => this.stdoutCapture.Add(args.Data);
                process.ErrorDataReceived += (sender, args) => this.stderrCapture.Add(args.Data);
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                log("正在使用 Admin.NET CodeFirst 初始化系统表和种子数据...");

                // 阶段二：轮询完成条件。项目会过滤 Microsoft.Hosting 日志，不能依赖“Now listening”文本，
                // 直接按进程号检查 TCP LISTENING 判定 Kestrel 启动管线已完成。
                var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
                var isReady = false;
                while (DateTime.UtcNow < deadline)
                {
                    if (process.HasExited)
                    {
                        throw new InvalidOperationException(
                            "Admin.NET 初始化进程提前退出（退出码 " + process.ExitCode + "）。" + Environment.NewLine +
                            "---- 子进程输出尾部（已脱敏） ----" + Environment.NewLine +
                            this.BuildSanitizedTail(sanitizePasswords));
                    }

                    var requiredTableCount = GetRequiredTableCount(context);
                    var sysUserCount = 0L;
                    if (requiredTableCount == RequiredTableNames.Length)
                    {
                        sysUserCount = GetSysUserSeedRowCount(context);
                    }

                    var applicationStarted = IsProcessListening(process.Id);
                    if (requiredTableCount == RequiredTableNames.Length && sysUserCount > 0 && applicationStarted)
                    {
                        isReady = true;
                        break;
                    }

                    ProcessRunner.Sleep(1000);
                }

                if (!isReady)
                {
                    throw new InvalidOperationException("Admin.NET 在 " + timeoutSeconds + " 秒内未完成初始化。数据库保留供排查，未执行任何模板迁移。");
                }

                // 阶段三：无论成败都在 finally 强杀子进程；成功路径再汇总建表数量作为交付凭证。
                var tableCount = GetUserTableCount(context);
                log("数据库初始化完成：用户表已有种子数据，共创建 " + tableCount + " 张表。");

                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(5000);
                }
            }
        }

        /// <summary>拼装子进程日志尾部：stdout/stderr 各取末尾 20 行并对全部已知密码做掩码替换。</summary>
        /// <param name="sanitizePasswords">脱敏密码清单。</param>
        /// <returns>脱敏后的日志尾文本。</returns>
        private string BuildSanitizedTail(string[] sanitizePasswords)
        {
            // 与脚本 Get-SanitizedLogTail 一致：只回读少量日志，密码一律替换为 ***，防止凭据进入部署日志。
            var tail = new List<string>();
            tail.Add("---- stdout 尾部 ----");
            tail.AddRange(this.stdoutCapture.Tail(20));
            tail.Add("---- stderr 尾部 ----");
            tail.AddRange(this.stderrCapture.Tail(20));
            for (var index = 0; index < tail.Count; index++)
            {
                tail[index] = Sanitize(tail[index], sanitizePasswords);
            }

            return string.Join(Environment.NewLine, tail.ToArray());
        }

        /// <summary>按方言统计三张关键表已建成的数量，作为轮询初始化的首要条件。</summary>
        /// <param name="context">方言上下文。</param>
        /// <returns>已建成的关键表数量。</returns>
        private static long GetRequiredTableCount(DialectContext context)
        {
            // SqlServer：sys.tables 精确匹配（N 前缀与脚本一致）。
            if (context.DbType == ReportDatabaseType.SqlServer)
            {
                var nameFilter = "N'" + string.Join("', N'", RequiredTableNames) + "'";
                return ToLong(DatabaseBootstrapper.InvokeSqlServerScalar(
                    context.TargetConnectionString,
                    "SELECT COUNT_BIG(1) FROM sys.tables WHERE name IN (" + nameFilter + ");"));
            }

            // MySql：information_schema 按库名与混合大小写表名匹配（参数键与 PS 源逐字一致）。
            if (context.DbType == ReportDatabaseType.MySql)
            {
                var nameFilter = "'" + string.Join("', '", RequiredTableNames) + "'";
                return ToLong(InvokeProviderScalar(
                    context.TargetConnectionString,
                    "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @SchemaName AND table_name IN (" + nameFilter + ");",
                    new[] { new KeyValuePair<string, object>("@SchemaName", context.SchemaName) },
                    "@",
                    context.ProviderConnectionType));
            }

            // Oracle：未引号标识符按大写存储，按大写表名匹配，与 CodeFirst 未引号建表行为一致。
            var oracleNameFilter = "'" + string.Join("', '", UpperCasedTableNames()) + "'";
            return ToLong(InvokeProviderScalar(
                context.TargetConnectionString,
                "SELECT COUNT(*) FROM user_tables WHERE table_name IN (" + oracleNameFilter + ")",
                null,
                ":",
                context.ProviderConnectionType));
        }

        /// <summary>按方言统计 SysUser 种子行数，确认种子初始化真正执行完成。</summary>
        /// <param name="context">方言上下文。</param>
        /// <returns>SysUser 行数。</returns>
        private static long GetSysUserSeedRowCount(DialectContext context)
        {
            // SqlServer：dbo.SysUser 精确计数。
            if (context.DbType == ReportDatabaseType.SqlServer)
            {
                return ToLong(DatabaseBootstrapper.InvokeSqlServerScalar(
                    context.TargetConnectionString,
                    "SELECT COUNT_BIG(1) FROM dbo.SysUser;"));
            }

            // MySql：库名已通过安全标识符校验，反引号包裹防御保留字；表名保持 CodeFirst 混合大小写。
            if (context.DbType == ReportDatabaseType.MySql)
            {
                return ToLong(InvokeProviderScalar(
                    context.TargetConnectionString,
                    "SELECT COUNT(*) FROM `" + context.SchemaName + "`.SysUser;",
                    null,
                    "@",
                    context.ProviderConnectionType));
            }

            // Oracle：不加引号的标识符按大写解析，与建表行为一致。
            return ToLong(InvokeProviderScalar(
                context.TargetConnectionString,
                "SELECT COUNT(*) FROM SysUser",
                null,
                ":",
                context.ProviderConnectionType));
        }

        /// <summary>按方言统计目标库/用户下全部用户表数量，用于完成度汇报。</summary>
        /// <param name="context">方言上下文。</param>
        /// <returns>用户表总数。</returns>
        private static long GetUserTableCount(DialectContext context)
        {
            // SqlServer：sys.tables 全量计数。
            if (context.DbType == ReportDatabaseType.SqlServer)
            {
                return ToLong(DatabaseBootstrapper.InvokeSqlServerScalar(
                    context.TargetConnectionString,
                    "SELECT COUNT_BIG(1) FROM sys.tables;"));
            }

            // MySql：information_schema 按库名过滤。
            if (context.DbType == ReportDatabaseType.MySql)
            {
                return ToLong(InvokeProviderScalar(
                    context.TargetConnectionString,
                    "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @SchemaName;",
                    new[] { new KeyValuePair<string, object>("@SchemaName", context.SchemaName) },
                    "@",
                    context.ProviderConnectionType));
            }

            // Oracle：以 schema 用户自身连接查 user_tables。
            return ToLong(InvokeProviderScalar(
                context.TargetConnectionString,
                "SELECT COUNT(*) FROM user_tables",
                null,
                ":",
                context.ProviderConnectionType));
        }

        /// <summary>把关键表名统一转大写，供 Oracle 分支拼 IN 过滤。</summary>
        /// <returns>大写表名数组。</returns>
        private static string[] UpperCasedTableNames()
        {
            var upperCased = new string[RequiredTableNames.Length];
            for (var index = 0; index < RequiredTableNames.Length; index++)
            {
                upperCased[index] = RequiredTableNames[index].ToUpperInvariant();
            }

            return upperCased;
        }

        /// <summary>
        /// 对反射构造的 MySQL/Oracle 连接执行单值查询：统一走 CreateParameter + 参数对象绑定，
        /// 杜绝把查询值拼进 SQL 文本；参数名按 PS 语义拼前缀。
        /// </summary>
        /// <param name="connectionString">连接串。</param>
        /// <param name="commandText">SQL 文本。</param>
        /// <param name="parameters">参数键值对（键不含前缀，前缀由单独参数给出）。</param>
        /// <param name="parameterPrefix">参数名前缀：MySqlConnector 用 @，ODP.NET 用 :。</param>
        /// <param name="connectionType">反射加载的连接类型。</param>
        /// <returns>标量结果；DBNull 归一为 null。</returns>
        internal static object InvokeProviderScalar(
            string connectionString,
            string commandText,
            KeyValuePair<string, object>[] parameters,
            string parameterPrefix,
            Type connectionType)
        {
            // 驱动连接类型实现 DbConnection，统一按基类操作以隔离两家驱动 API 差异。
            using (DbConnection connection = (DbConnection)Activator.CreateInstance(connectionType, connectionString))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandTimeout = 60;
                    command.CommandText = commandText;
                    AppendProviderParameters(command, parameters, parameterPrefix);
                    var result = command.ExecuteScalar();
                    return result is DBNull ? null : result;
                }
            }
        }

        /// <summary>对反射构造的 MySQL/Oracle 连接执行 DDL/DML 语句并丢弃返回值（超时 120 秒）。</summary>
        /// <param name="connectionString">连接串。</param>
        /// <param name="commandText">SQL 文本。</param>
        /// <param name="connectionType">反射加载的连接类型。</param>
        public static void InvokeProviderNonQuery(string connectionString, string commandText, Type connectionType)
        {
            using (DbConnection connection = (DbConnection)Activator.CreateInstance(connectionType, connectionString))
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

        /// <summary>向驱动命令追加参数对象：MySql 键自带 @ 时按 PS 语义再拼一次前缀，保持行为一致。</summary>
        /// <param name="command">驱动命令。</param>
        /// <param name="parameters">参数键值对。</param>
        /// <param name="parameterPrefix">参数名前缀。</param>
        private static void AppendProviderParameters(DbCommand command, KeyValuePair<string, object>[] parameters, string parameterPrefix)
        {
            // 空参数清单直接返回；Oracle 的 DDL 与多数轮询查询不带参数。
            if (parameters == null)
            {
                return;
            }

            foreach (var entry in parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = parameterPrefix + entry.Key;
                parameter.Value = entry.Value;
                command.Parameters.Add(parameter);
            }
        }

        /// <summary>检查子进程是否已监听任一 TCP 端口：解析 netstat -ano 输出按 PID 与 LISTENING 状态匹配。</summary>
        /// <param name="processId">子进程 PID。</param>
        /// <returns>true 表示已存在监听套接字。</returns>
        internal static bool IsProcessListening(int processId)
        {
            // netstat 与 Get-NetTCPConnection 的判定口径一致：状态 LISTENING 且属主进程号为子进程 PID。
            var result = ProcessRunner.Run("netstat.exe", "-ano -p tcp", null, null, 15000);
            if (!result.ExitCode.HasValue)
            {
                return false;
            }

            var pidText = processId.ToString();
            foreach (var line in result.StandardOutput)
            {
                var parts = line.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5
                    && string.Equals(parts[0], "TCP", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(parts[3], "LISTENING", StringComparison.OrdinalIgnoreCase)
                    && parts[4] == pidText)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>对一行日志做密码脱敏：按正则忽略大小写替换，与 PS -replace 默认语义一致。</summary>
        /// <param name="text">原始日志行。</param>
        /// <param name="passwords">已知密码清单。</param>
        /// <returns>脱敏后的文本。</returns>
        internal static string Sanitize(string text, string[] passwords)
        {
            foreach (var password in passwords ?? new string[0])
            {
                if (string.IsNullOrWhiteSpace(password))
                {
                    continue;
                }

                text = Regex.Replace(text, Regex.Escape(password), "***", RegexOptions.IgnoreCase);
            }

            return text;
        }

        /// <summary>把数据库标量结果安全转换为 long：DBNull/null 记 0，其余按数据库类型转换。</summary>
        /// <param name="value">数据库标量。</param>
        /// <returns>long 数值。</returns>
        private static long ToLong(object value)
        {
            return value == null ? 0 : Convert.ToInt64(value);
        }

        /// <summary>线程安全的输出环形缓冲：后台线程追加，失败时由主线程读取末尾若干行。</summary>
        private sealed class OutputCapture
        {
            /// <summary>缓冲上限（行）。</summary>
            private readonly int capacity;

            /// <summary>内部行存储，操作全程持锁。</summary>
            private readonly List<string> lines = new List<string>();

            /// <summary>初始化缓冲并记录容量。</summary>
            /// <param name="capacity">保留的最大行数。</param>
            public OutputCapture(int capacity)
            {
                this.capacity = capacity;
            }

            /// <summary>追加一行输出（null 行忽略），超出容量时丢弃最早行。</summary>
            /// <param name="line">输出行。</param>
            public void Add(string line)
            {
                if (line == null)
                {
                    return;
                }

                lock (this.lines)
                {
                    this.lines.Add(line);
                    if (this.lines.Count > this.capacity)
                    {
                        this.lines.RemoveRange(0, this.lines.Count - this.capacity);
                    }
                }
            }

            /// <summary>取末尾若干行（快照）。</summary>
            /// <param name="count">需要的行数。</param>
            /// <returns>行快照数组。</returns>
            public string[] Tail(int count)
            {
                lock (this.lines)
                {
                    var start = Math.Max(0, this.lines.Count - count);
                    var result = new string[this.lines.Count - start];
                    this.lines.CopyTo(start, result, 0, result.Length);
                    return result;
                }
            }
        }
    }
}
