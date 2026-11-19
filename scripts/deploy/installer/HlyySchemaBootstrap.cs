// <copyright file="HlyySchemaBootstrap.cs" company="hd-report-center">
// 合理用药受控空库初始化：平移自 HD.RationalDrug.Setup 的 RunSchemaInit/LaunchBackend/WaitBackendReady/
// PollTables/StopBackend/Tail——目标必须为空库 → 维护模式（Development + AllowSchemaMigration）启动真实
// 后端建满基线表 → 停止 → Database.json 切生产态 → Production 配置探活 → 停止。net48 化：进程树终止改走
// taskkill /T（net48 无 Kill(entireProcessTree)），HTTP 探活用 HttpWebRequest。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Net;
    using System.Text;
    using System.Text.RegularExpressions;
    using System.Threading;

    /// <summary>
    /// 合理用药库结构引导器：空库门禁（status tables=0 拒绝非空库）→ 维护模式真实后端建表+种子
    /// （HTTP 就绪且表数达基线）→ 停止 → 生产态 Database.json → Production 探活（安全校验拒绝启动即失败）
    /// → 停止。所有成败判据与 B 侧逐条一致（基线表数取产品档案 128）。
    /// </summary>
    public static class HlyySchemaBootstrap
    {
        /// <summary>维护模式后端就绪等待上限（秒），与 B 侧一致。</summary>
        private const int MaintenanceReadyTimeoutSeconds = 15 * 60;

        /// <summary>Production 探活等待上限（秒），与 B 侧一致。</summary>
        private const int ProductionProbeTimeoutSeconds = 3 * 60;

        /// <summary>表数轮询总上限（秒），与 B 侧一致（连续两次一致即取值，10 分钟兜底）。</summary>
        private const int PollTablesTimeoutSeconds = 10 * 60;

        /// <summary>
        /// 执行受控空库初始化全链；任何一步失败即抛错终止，数据库保留供排查（不做回滚/删库动作）。
        /// </summary>
        /// <param name="options">部署参数（后端物理路径与目录导入工具路径取包布局）。</param>
        /// <param name="dbTypeText">数据库方言文本（status 工具与 Database.json 共用）。</param>
        /// <param name="connectionString">完整连接串（含密码，绝不回显）。</param>
        /// <param name="port">后端探活端口（表单后端端口）。</param>
        /// <param name="log">部署日志回调。</param>
        public static void Run(DeploymentOptions options, string dbTypeText, string connectionString, int port, Action<string> log)
        {
            // 阶段一：空库门禁——目标已有任何用户表即拒绝初始化，走升级流程而非覆盖。
            log("检查目标库是否为空库…");
            var status = HlyyCatalogImporter.RunTool(
                HlyyCatalogImporter.ResolveToolPath(options),
                new[] { "status", "--dbtype", dbTypeText, "--conn", connectionString },
                null,
                2 * 60 * 1000);
            if (status.ExitCode != 0)
            {
                throw new InvalidOperationException("目标库状态查询失败：" + HlyyCatalogImporter.FirstLine(status.Error) + "；请确认数据库已创建且连接串可用。");
            }

            var tables = HlyyCatalogImporter.ParseStatus(status.Output, "tables");
            if (tables != 0)
            {
                throw new InvalidOperationException("目标库已有" + tables + "张表，不是空库；初始化拒绝执行，请按统一部署手册走升级流程。");
            }

            // 阶段二：维护模式启动真实后端（Development + AllowSchemaMigration），等 HTTP 就绪且表数达基线。
            var entryPath = Path.Combine(options.BackendPhysicalPath, "Admin.NET.Web.Entry.exe");
            if (!File.Exists(entryPath))
            {
                throw new FileNotFoundException("后端入口程序不存在：" + entryPath);
            }

            log("启动后端（Development维护模式，HlyyDeployment:AllowSchemaMigration=true）…");
            var maintenanceRun = LaunchBackend(
                entryPath,
                new[]
                {
                    new EnvPair("ASPNETCORE_ENVIRONMENT", "Development"),
                    new EnvPair("HlyyDeployment__AllowSchemaMigration", "true"),
                    new EnvPair("ASPNETCORE_URLS", "http://127.0.0.1:" + port)
                });
            try
            {
                if (!WaitBackendReady(maintenanceRun.Process, port, TimeSpan.FromSeconds(MaintenanceReadyTimeoutSeconds), log))
                {
                    throw new InvalidOperationException("维护模式后端未就绪（15分钟超时或进程提前退出）。后端输出尾部：" + Tail(maintenanceRun.Output));
                }

                var readyTables = PollTables(options, dbTypeText, connectionString, log);
                if (readyTables < ProductProfile.Current.BaselineTableCount)
                {
                    throw new InvalidOperationException("初始化后表数" + readyTables + "低于空库基线" + ProductProfile.Current.BaselineTableCount + "；初始化不完整，请检查日志。");
                }

                log("空库基线建立：" + readyTables + "张表（含框架种子与规则种子）。");
            }
            finally
            {
                StopBackend(maintenanceRun.Process, log);
            }

            // 阶段三：切生产态（全部初始化开关关闭）——安装器自产文件的覆写属同一安装事务的合法推进。
            HlyyConfigGenerator.WriteDatabaseJson(options.BackendPhysicalPath, dbTypeText, connectionString, false, log);

            // 阶段四：Production 探活——真实安全门禁校验，拒绝启动（开关未关/缺配置）在这里暴露而不是上线后。
            log("以Production配置试启动（仅探活，完成后自动停止）…");
            var productionRun = LaunchBackend(
                entryPath,
                new[]
                {
                    new EnvPair("ASPNETCORE_ENVIRONMENT", "Production"),
                    new EnvPair("ASPNETCORE_URLS", "http://127.0.0.1:" + port)
                });
            try
            {
                if (!WaitBackendReady(productionRun.Process, port, TimeSpan.FromSeconds(ProductionProbeTimeoutSeconds), log))
                {
                    throw new InvalidOperationException("Production探活未通过（3分钟超时或进程提前退出，可能安全校验拒绝启动）。后端输出尾部：" + Tail(productionRun.Output));
                }

                log("Production探活通过（安全校验+启动成功）。");
            }
            finally
            {
                StopBackend(productionRun.Process, log);
            }
        }

        /// <summary>后端子进程运行上下文：进程句柄与持续累积的输出缓冲（仅失败时取尾部诊断）。</summary>
        private sealed class BackendRun
        {
            /// <summary>后端进程句柄。</summary>
            public Process Process;

            /// <summary>输出缓冲（stdout+stderr 合并，线程安全追加）。</summary>
            public StringBuilder Output = new StringBuilder();
        }

        /// <summary>子进程环境变量键值对。</summary>
        private sealed class EnvPair
        {
            /// <summary>变量名。</summary>
            public readonly string Key;

            /// <summary>变量值。</summary>
            public readonly string Value;

            /// <summary>构造键值对。</summary>
            /// <param name="key">变量名。</param>
            /// <param name="value">变量值。</param>
            public EnvPair(string key, string value)
            {
                this.Key = key;
                this.Value = value;
            }
        }

        /// <summary>启动后端进程：隐藏窗口、注入环境变量、持续收集输出（进程提前退出时用于诊断，不回显全部原文）。</summary>
        /// <param name="entryPath">后端入口 exe 完整路径。</param>
        /// <param name="environment">注入子进程的环境变量清单。</param>
        /// <returns>后端运行上下文。</returns>
        private static BackendRun LaunchBackend(string entryPath, EnvPair[] environment)
        {
            var start = new ProcessStartInfo
            {
                FileName = entryPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(entryPath)
            };
            foreach (var pair in environment)
            {
                start.EnvironmentVariables[pair.Key] = pair.Value;
            }

            var process = Process.Start(start);
            if (process == null)
            {
                throw new InvalidOperationException("无法启动后端进程。");
            }

            var run = new BackendRun { Process = process };
            process.OutputDataReceived += (sender, args) => AppendOutput(run.Output, args.Data);
            process.ErrorDataReceived += (sender, args) => AppendOutput(run.Output, args.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return run;
        }

        /// <summary>线程安全追加一行子进程输出；null 行忽略。</summary>
        /// <param name="builder">输出缓冲。</param>
        /// <param name="line">输出行。</param>
        private static void AppendOutput(StringBuilder builder, string line)
        {
            if (line == null)
            {
                return;
            }

            lock (builder)
            {
                builder.AppendLine(line);
            }
        }

        /// <summary>后端就绪等待：HTTP 任意响应即就绪（与 B 侧口径一致）；进程提前退出立即返回 false。</summary>
        /// <param name="process">后端进程。</param>
        /// <param name="port">探活端口。</param>
        /// <param name="timeout">等待上限。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>true 表示已就绪。</returns>
        private static bool WaitBackendReady(Process process, int port, TimeSpan timeout, Action<string> log)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (process.HasExited)
                {
                    log("后端进程已退出（退出码" + process.ExitCode + "）。");
                    return false;
                }

                if (ProbeAnyResponse(port))
                {
                    return true;
                }

                Thread.Sleep(3000);
            }

            return false;
        }

        /// <summary>对 127.0.0.1:port 发一次 GET：任意 HTTP 响应（含 4xx/5xx 状态码）即视为应用已在响应。</summary>
        /// <param name="port">目标端口。</param>
        /// <returns>true 表示拿到任意 HTTP 响应。</returns>
        private static bool ProbeAnyResponse(int port)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/");
                request.Method = "GET";
                request.Timeout = 5000;
                request.ReadWriteTimeout = 5000;
                request.Proxy = null;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    return true;
                }
            }
            catch (WebException ex)
            {
                // 带响应的 WebException（404/5xx 等）说明 HTTP 栈已在应答，同样判定就绪。
                return ex.Response != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>轮询目标库表数直到连续两次一致（间隔5秒）；总上限10分钟，超时抛错。</summary>
        /// <param name="options">部署参数（status 工具路径取包布局）。</param>
        /// <param name="dbTypeText">数据库方言文本。</param>
        /// <param name="connectionString">完整连接串。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>稳定的用户表数量。</returns>
        private static int PollTables(DeploymentOptions options, string dbTypeText, string connectionString, Action<string> log)
        {
            var deadline = DateTime.UtcNow.AddSeconds(PollTablesTimeoutSeconds);
            var last = -1;
            while (DateTime.UtcNow < deadline)
            {
                var status = HlyyCatalogImporter.RunTool(
                    HlyyCatalogImporter.ResolveToolPath(options),
                    new[] { "status", "--dbtype", dbTypeText, "--conn", connectionString },
                    null,
                    2 * 60 * 1000);
                if (status.ExitCode == 0)
                {
                    var currentTables = HlyyCatalogImporter.ParseStatus(status.Output, "tables");
                    if (currentTables == last)
                    {
                        return currentTables;
                    }

                    last = currentTables;
                }

                Thread.Sleep(5000);
            }

            throw new TimeoutException("表数轮询10分钟未稳定；请检查数据库负载与日志。");
        }

        /// <summary>停止后端进程树（taskkill /T /F，net48 无进程树 Kill API）；已退出则忽略。</summary>
        /// <param name="process">后端进程。</param>
        /// <param name="log">部署日志回调。</param>
        private static void StopBackend(Process process, Action<string> log)
        {
            try
            {
                if (!process.HasExited)
                {
                    ProcessRunner.Run("taskkill", "/F /T /PID " + process.Id, null, null, 15000);
                    process.WaitForExit(30000);
                    log("后端进程已停止。");
                }
            }
            catch (Exception ex)
            {
                log("停止后端进程时出现异常：" + ex.GetType().Name);
            }
            finally
            {
                process.Dispose();
            }
        }

        /// <summary>取诊断缓冲尾部（最多2000字符），避免整段启动输出淹没日志。</summary>
        /// <param name="builder">输出缓冲。</param>
        /// <returns>尾部文本。</returns>
        private static string Tail(StringBuilder builder)
        {
            string text;
            lock (builder)
            {
                text = builder.ToString();
            }

            if (text.Length <= 2000)
            {
                return text;
            }

            return "…(" + (text.Length - 2000) + "字符省略)…" + text.Substring(text.Length - 2000);
        }
    }
}
