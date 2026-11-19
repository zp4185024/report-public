// <copyright file="ConsoleInstaller.cs" company="hd-report-center">
// 无人值守安装入口：平移自 HD.RationalDrug.Setup 的 Program.Main(install 分流) + ConsoleInstaller——
// `hd-rational-drug-setup.exe install --dbtype SqlServer --conn "..." [--port 48280] [--datasets a,b|all]
// [--skip-schema-init] [--skip-catalog]`：包自检 → 配置生成 → 受控初始化 → 基础数据导入；
// 失败退出码 1 并说明阶段，参数缺失退出码 2。仅合理用药档案启用（报表中心保持无 CLI 的历史行为）。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Text;

    /// <summary>
    /// 无人值守安装器：与 GUI 编排共用同一批已验证实现件（HlyyPackageChecker/HlyyConfigGenerator/
    /// HlyySchemaBootstrap/HlyyCatalogImporter），行为口径一致；输出经 Console 行级写出（重定向采集可用）。
    /// </summary>
    public static class ConsoleInstaller
    {
        /// <summary>install 参数解析与执行；成功退出 0。</summary>
        /// <param name="arguments">install 之后的全部参数。</param>
        /// <returns>进程退出码。</returns>
        public static int Run(string[] arguments)
        {
            // 输出被重定向（管道/日志采集）时无控制台句柄，设置编码会抛IOException；仅在交互控制台下设置。
            if (!Console.IsOutputRedirected)
            {
                Console.OutputEncoding = Encoding.UTF8;
            }

            var packageRoot = (string)null;
            var deployRoot = string.Empty;
            var port = ProductProfile.Current.DefaultBackendPort;
            string dbTypeText = null;
            string connectionString = null;
            var datasets = (List<string>)null;
            var skipSchema = false;
            var skipCatalog = false;
            for (var index = 0; index < arguments.Length; index++)
            {
                if (!arguments[index].StartsWith("--", StringComparison.Ordinal))
                {
                    continue;
                }

                var key = arguments[index].Substring(2);
                string value = null;
                if (index + 1 < arguments.Length && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    index++;
                    value = arguments[index];
                }

                switch (key)
                {
                    case "dbtype":
                        dbTypeText = value;
                        break;
                    case "conn":
                        connectionString = value;
                        break;
                    case "port":
                        {
                            int parsedPort;
                            if (int.TryParse(value, out parsedPort))
                            {
                                port = parsedPort;
                            }

                            break;
                        }

                    case "package-root":
                        packageRoot = value;
                        break;
                    case "deploy-root":
                        deployRoot = (value ?? string.Empty).Trim().TrimEnd('\\');
                        break;
                    case "datasets":
                        datasets = SplitNames(value);
                        break;
                    case "skip-schema-init":
                        skipSchema = true;
                        break;
                    case "skip-catalog":
                        skipCatalog = true;
                        break;
                }
            }

            if (packageRoot == null)
            {
                // 缺省包根 = exe 所在目录（安装器固定在包根运行）。
                packageRoot = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            }

            if (!string.Equals(dbTypeText, "SqlServer", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(connectionString)
                || connectionString.Contains("CHANGE_ME"))
            {
                Console.WriteLine("用法：" + AppDomain.CurrentDomain.FriendlyName + " install --dbtype SqlServer --conn \"<连接串>\" [--port "
                    + ProductProfile.Current.DefaultBackendPort + "] [--package-root <目录>] [--datasets a,b|all] [--skip-schema-init] [--skip-catalog]");
                Console.WriteLine("目标库必须已预先建为空库；已有数据的库禁止初始化，请按统一部署手册走升级流程。");
                return 2;
            }

            var log = new Action<string>(message => Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message));
            try
            {
                List<string> datasetNames;
                string batchNote;
                var problems = HlyyPackageChecker.VerifyPackage(packageRoot, log, out datasetNames, out batchNote);
                if (problems.Count > 0)
                {
                    foreach (var problem in problems)
                    {
                        log("自检： " + problem);
                    }

                    throw new InvalidOperationException("包完整性自检未通过；请完整解压部署包。");
                }

                log("包完整性自检通过；" + datasetNames.Count + "个数据集" + batchNote + "。");
                if (datasets == null || (datasets.Count == 1 && datasets[0] == "all"))
                {
                    datasets = datasetNames;
                }

                var unknown = datasets.FindAll(name => !datasetNames.Contains(name));
                if (unknown.Count > 0)
                {
                    throw new InvalidOperationException("未知数据集：" + string.Join(",", unknown.ToArray()));
                }

                var options = new DeploymentOptions
                {
                    PackageRoot = packageRoot,
                    BackendPort = port,
                    DbType = ReportDatabaseType.SqlServer,
                    SkipDatabaseInit = skipSchema,
                    DeployRoot = deployRoot
                };

                // CLI 与 GUI 不同：调用方自备完整连接串（--conn 原文直接使用，不再按表单参数拼装）。
                HlyyDeployStaging.Materialize(options, log);
                HlyyConfigGenerator.Generate(options, dbTypeText, connectionString, !skipSchema, log);
                if (!skipSchema)
                {
                    HlyySchemaBootstrap.Run(options, dbTypeText, connectionString, port, log);
                }
                else
                {
                    log("按参数跳过数据库初始化。");
                }

                if (!skipCatalog && datasets.Count > 0)
                {
                    HlyyCatalogImporter.Import(options, dbTypeText, connectionString, datasets, log);
                }
                else
                {
                    log("按参数跳过基础数据导入。");
                }

                log("安装完成：空库基线与基础数据就绪；IIS/nginx 托管请继续运行安装器图形界面完成（或按部署手册手工接入）。");
                return 0;
            }
            catch (Exception ex)
            {
                log("安装失败：" + ex.Message);
                return 1;
            }
        }

        /// <summary>拆分逗号分隔的数据集名清单（去空项、去首尾空白）。</summary>
        /// <param name="value">逗号分隔原文。</param>
        /// <returns>名称清单；原文为空返回 null。</returns>
        private static List<string> SplitNames(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }

            var names = new List<string>();
            foreach (var part in value.Split(','))
            {
                var trimmed = part.Trim();
                if (trimmed.Length > 0)
                {
                    names.Add(trimmed);
                }
            }

            return names;
        }
    }
}
