// <copyright file="MachineEnvironment.cs" company="hd-report-center">
// 数据库运行时环境变量通道：与 Deploy-ReportCenterIis.ps1 的 Set-MachineDatabaseEnvironment 语义一致，
// 并补齐 2026-11-17 现场定案的缺口——只持久化密码会让 IIS 后端回退包内 Database.json 的开发占位连接串。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;

    /// <summary>
    /// 数据库运行时环境变量写入：机器级注册表通道供 IIS 工作进程在服务器重启后仍能读到；
    /// 连接串（按表单参数实时构建、含密码）与密码各自独立持久化，值永不写入部署日志。
    /// </summary>
    public static class MachineEnvironment
    {
        /// <summary>主库连接串环境变量名（产品档案）：设置后应用优先读它，密码变量保持不动。</summary>
        public static string ConnectionStringVariable
        {
            get { return ProductProfile.Current.DbConnectionStringVariable; }
        }

        /// <summary>主库密码环境变量名（产品档案）：凭据只经环境变量传递，绝不写入配置文件或命令行。</summary>
        public static string PasswordVariable
        {
            get { return ProductProfile.Current.DbPasswordVariable; }
        }

        /// <summary>
        /// 按表单数据库参数构建完整连接串并持久化为机器级环境变量（真实部署恒执行，不依赖“持久化密码”勾选）：
        /// IIS 后端进程只认机器级环境变量，缺该变量时后端回退包内 Database.json 的开发占位值，必然连错库
        /// （2026-11-17 现场B机“部署成功但接口无响应”的根因）。连接串同步写入进程级变量供本进程内其他子系统复用。
        /// </summary>
        /// <param name="options">部署参数（表单校验后的数据库段）。</param>
        /// <param name="log">部署日志回调。</param>
        public static void PersistRuntimeConnectionString(DeploymentOptions options, Action<string> log)
        {
            // 阶段一：密码只来自进程环境变量（表单在部署启动前写入）；缺失时不抛错而是降级提示，
            // 让“跳过数据库初始化且未填密码”的更新部署照常推进——后端连接串以既有机器级变量/
            // 同步过的 Database.json 为准（步骤 3 会把机器级既有串同步进 Database.json 兜底）。
            var password = Environment.GetEnvironmentVariable(PasswordVariable, EnvironmentVariableTarget.Process);
            if (string.IsNullOrWhiteSpace(password))
            {
                log("[提示] 未提供数据库密码，跳过连接串环境变量持久化：后端连接串以既有机器级变量与"
                    + "同步过的 Database.json 为准；两者皆为开发占位值时接口会连库失败，请补填密码重跑部署。");
                return;
            }

            // 阶段二：构建连接串并双写（进程级 + 机器级注册表）；值含密码，日志只确认落盘事实不回显内容。
            var connectionString = DatabaseBootstrapper.BuildRuntimeConnectionString(options, password);
            Environment.SetEnvironmentVariable(ConnectionStringVariable, connectionString, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable(ConnectionStringVariable, connectionString, EnvironmentVariableTarget.Machine);
            log("==> 已按表单数据库参数构建连接串并持久化为机器级 " + ConnectionStringVariable
                + "（值含密码不回显；IIS 工作进程重启后仍生效，后端优先读它而非包内 Database.json）。");
        }

        /// <summary>
        /// 把当前进程内的主库密码持久化为机器级环境变量（“持久化密码”勾选对应项）：密码只经环境变量传递，
        /// 绝不写入配置文件或命令行；进程内密码缺失视为无可持久化内容并抛错，与部署脚本失败提示一致。
        /// </summary>
        /// <param name="log">部署日志回调。</param>
        public static void PersistPasswordOnly(Action<string> log)
        {
            var password = Environment.GetEnvironmentVariable(PasswordVariable, EnvironmentVariableTarget.Process);
            if (string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException(
                    "当前进程未设置 " + PasswordVariable + "，无法持久化。");
            }

            Environment.SetEnvironmentVariable(PasswordVariable, password, EnvironmentVariableTarget.Machine);
            log("==> 已把 " + PasswordVariable + " 持久化为机器级环境变量。");
        }

        /// <summary>
        /// 持久化当前进程内的全部数据库环境变量为机器级变量（兼容入口）：连接串与密码各自非空才写入，
        /// 两者皆空抛错。新部署链路请优先用 PersistRuntimeConnectionString + PersistPasswordOnly 组合。
        /// </summary>
        /// <param name="log">部署日志回调。</param>
        public static void PersistDatabaseEnvironment(Action<string> log)
        {
            var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable, EnvironmentVariableTarget.Process);
            var password = Environment.GetEnvironmentVariable(PasswordVariable, EnvironmentVariableTarget.Process);
            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                Environment.SetEnvironmentVariable(ConnectionStringVariable, connectionString, EnvironmentVariableTarget.Machine);
                log("==> 已把 " + ConnectionStringVariable + " 持久化为机器级环境变量。");
            }

            if (!string.IsNullOrWhiteSpace(password))
            {
                PersistPasswordOnly(log);
            }

            if (string.IsNullOrWhiteSpace(connectionString) && string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException(
                    "当前进程未设置 " + ConnectionStringVariable + " / " + PasswordVariable + "，无法持久化。");
            }
        }
    }
}
