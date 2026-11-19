// <copyright file="DeploymentOrchestrator.cs" company="hd-report-center">
// 部署总编排器：移植 start-deploy.ps1 的无人值守主流程——预检 → IIS 后端与数据库 → nginx 挂载 →
// 防火墙 → 摘要；逐步向日志回调回写进度，干跑模式复刻 WhatIf 只打印计划不做变更。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.IO;

    /// <summary>
    /// 部署总编排：每个阶段失败即抛错终止（与部署链脚本 ErrorActionPreference=Stop 一致），
    /// 已完成的阶段不回滚——IIS 站点与数据库的幂等语义保证重跑安全；全程不调用 PowerShell。
    /// </summary>
    public sealed class DeploymentOrchestrator
    {
        /// <summary>部署步骤总数（产品档案）：与 Run/DeployBackend/RunHlyy 内各 RunStep 编号一一对应，供台账进度展示。</summary>
        internal static int TotalStepCount
        {
            get { return ProductProfile.Current.StepNames.Length; }
        }

        /// <summary>部署步骤名目录（1 起，与步骤编号一一对应）：步骤选择对话框与台账展示共用单一来源。</summary>
        internal static string[] StepNames
        {
            get { return ProductProfile.Current.StepNames; }
        }

        /// <summary>
        /// 执行完整部署：管理员与凭据预检 → IIS 后端站点 + 数据库初始化 → nginx 前端挂载 →
        /// 可选防火墙放行 → 交付验证（后端接口 / 前端页面 / 静态资源）→ 访问摘要；每步经台账记录
        /// （跑到第几步、卡在哪步、耗时与失败摘要，落 Bootstrap\deploy-state.txt），每一步失败即抛错
        /// 终止且已完成阶段幂等可续跑；selectedSteps 指定"本次只跑哪些步骤"（用户手动续跑诉求：
        /// null=全部；未勾选步骤记 SKIPPED 不执行，各步骤幂等保证按上次成果续做）。
        /// </summary>
        /// <param name="options">部署参数（表单已校验）。</param>
        /// <param name="log">部署日志回调（安装器已保证线程安全投递到 UI）。</param>
        /// <param name="confirmAction">需要用户拍板时的确认回调（如接管非提权 nginx）；null 按拒绝处理。</param>
        /// <param name="selectedSteps">本次执行的步骤序号集合（1 起）；null 表示全部步骤。</param>
        public void Run(DeploymentOptions options, Action<string> log, Func<string, bool> confirmAction = null, HashSet<int> selectedSteps = null)
        {
            // 合理用药档案走 13 步独立管线（含前后端落位/配置生成/空库门禁初始化/目录导入）；报表中心档案保持
            // 档案化之前的 10 步流程逐字节不变。
            if (ProductProfile.Current.IsHlyy)
            {
                this.RunHlyy(options, log, confirmAction, selectedSteps);
                return;
            }

            log("================ " + ProductProfile.Current.ProductTitle + "开始 ================");
            log("部署包位置：" + options.PackageRoot);
            if (options.DryRun)
            {
                log("干跑预览模式：只执行只读检查并打印计划，不会改动系统。");
            }

            if (selectedSteps != null)
            {
                log("本次手动选择执行 " + selectedSteps.Count + "/" + TotalStepCount + " 步："
                    + string.Join("、", selectedSteps) + "；未勾选步骤按上次部署成果跳过（幂等续跑）。");
            }

            // 部署步骤台账：开始时回放上一份结论（上次断在哪步），本次逐步记录 RUNNING/DONE/FAILED/SKIPPED。
            var journal = new DeploymentStepJournal(Path.Combine(options.PackageRoot, "Bootstrap"), TotalStepCount, log);

            try
            {
                // 步骤 1/10：只读预检，任何缺失都在改动系统前失败（管理员权限由 exe manifest 与此处双保险）。
                this.RunStep(journal, selectedSteps, 1, () =>
                {
                    IisDeployer.AssertAdministrator(log);
                    AssertDatabaseCredentialReady(options);
                });

                // 步骤 2~6/10：IIS 后端站点与数据库（web.config / 环境变量 / 初始化 / 运行时预检 / 站点编排）。
                log("==> 部署后端 IIS 站点（端口 " + options.BackendPort + "，前端站点跳过由 nginx 托管）");
                this.DeployBackend(options, journal, selectedSteps, log);

                // 步骤 7/10：挂载前端到机器现有 nginx（备份原配置，失败自动回滚）；跳过时记台账。
                var nginxPrefix = "（未启用或干跑预览）";
                this.RunStep(journal, selectedSteps, 7, () =>
                {
                    var nginxInstall = new NginxMounter { ConfirmAction = confirmAction }.MountFrontend(options, log);
                    if (nginxInstall == null)
                    {
                        throw new SkipStepException("干跑预览不改动 nginx");
                    }

                    nginxPrefix = nginxInstall.Prefix;
                }, options.SkipNginx, "-SkipNginx：前端挂载跳过");

                // 步骤 8/10：可选防火墙放行。
                this.RunStep(journal, selectedSteps, 8, () =>
                {
                    if (options.DryRun)
                    {
                        FirewallOpener.PreviewOpenPorts(options.NginxListenPort, options.BackendPort, log);
                        throw new SkipStepException("干跑预览：将放行 TCP " + options.NginxListenPort + " 与 " + options.BackendPort);
                    }

                    FirewallOpener.OpenPorts(options.NginxListenPort, options.BackendPort, log);
                }, !options.OpenFirewallPorts, "未勾选防火墙放行");

                // 步骤 9~10/10：交付验证——以真实 HTTP 请求确认"后端接口起来了、前端页面经 nginx 能访问、
                // 页面引用的静态资源不 404"；任何一环失败即抛错终止，杜绝"摘要全绿但页面白屏"的交付
                // （2026-11-16 现场实测教训）。失败时自动收集后端 stdout 日志与 IIS 事件日志进部署日志。
                this.RunStep(journal, selectedSteps, 9, () =>
                {
                    DeploymentVerifier.VerifyBackend(options.BackendPort, options.BackendPhysicalPath, log);
                }, options.DryRun, "干跑预览不执行交付验证");

                this.RunStep(journal, selectedSteps, 10, () =>
                {
                    DeploymentVerifier.VerifyFrontendDelivery(options.NginxListenPort, log);
                }, options.DryRun || options.SkipNginx, options.DryRun ? "干跑预览不执行交付验证" : "已跳过 nginx，前端恒由 nginx 托管仅验后端");

                // 阶段尾：输出访问摘要，作为一键部署的最终交付凭证；台账记成功结论。
                this.WriteStartSummary(options, nginxPrefix, log);
                journal.RecordResult(true, selectedSteps == null ? "全部步骤完成，交付验证通过" : "勾选步骤执行完成");
            }
            catch (Exception ex)
            {
                // 台账记失败结论（下一次部署开始时回放给现场），异常原样上抛由安装器弹窗展示根因链。
                journal.RecordResult(false, ex.Message);
                throw;
            }
        }

        /// <summary>
        /// 合理用药 13 步管线：预检 → 包完整性与基础数据自检 → 前后端落位 → 生成运行配置 → 连接配置持久化 →
        /// 空库门禁+维护初始化+Production探活 → 基础数据导入 → 运行时/ANCM 预检 → IIS 编排 →
        /// nginx 挂载 → 防火墙 → 交付验证（后端/前端）；干跑模式只跑只读两步并打印计划。
        /// 全部已验证件取自 HD.RationalDrug.Setup 的 EnsureConfigs/RunSchemaInit/ImportCatalog 平移版。
        /// </summary>
        /// <param name="options">部署参数（表单已校验）。</param>
        /// <param name="log">部署日志回调。</param>
        /// <param name="confirmAction">需要用户拍板时的确认回调；null 按拒绝处理。</param>
        /// <param name="selectedSteps">本次执行的步骤序号集合（1 起）；null 表示全部步骤。</param>
        private void RunHlyy(DeploymentOptions options, Action<string> log, Func<string, bool> confirmAction, HashSet<int> selectedSteps)
        {
            log("================ " + ProductProfile.Current.ProductTitle + "开始 ================");
            log("部署包位置：" + options.PackageRoot);
            if (options.DryRun)
            {
                log("干跑预览模式：只执行只读检查并打印计划，不会改动系统。");
            }

            if (selectedSteps != null)
            {
                log("本次手动选择执行 " + selectedSteps.Count + "/" + TotalStepCount + " 步："
                    + string.Join("、", selectedSteps) + "；未勾选步骤按上次部署成果跳过（幂等续跑）。");
            }

            var journal = new DeploymentStepJournal(Path.Combine(options.PackageRoot, "Bootstrap"), TotalStepCount, log);
            try
            {
                // 管线输入：密码来自进程环境变量（表单部署前写入），连接串按表单参数构建（SqlServer 形态），
                // 供配置生成/初始化/导入三段共用；值含密码，日志不回显。
                var password = Environment.GetEnvironmentVariable(MachineEnvironment.PasswordVariable, EnvironmentVariableTarget.Process);
                var dbTypeText = options.DbType.ToString();
                var connectionString = DatabaseBootstrapper.BuildRuntimeConnectionString(options, password);

                // 步骤 1/13：只读预检——管理员令牌与数据库凭据（仅需要初始化时强制）。
                this.RunStep(journal, selectedSteps, 1, () =>
                {
                    IisDeployer.AssertAdministrator(log);
                    AssertDatabaseCredentialReady(options);
                });

                // 步骤 2/13：包完整性与基础数据自检——必需文件 + manifest 逐文件摘要 + 目录冻结包核对。
                this.RunStep(journal, selectedSteps, 2, () =>
                {
                    List<string> datasetNames;
                    string batchNote;
                    var problems = HlyyPackageChecker.VerifyPackage(options.PackageRoot, log, out datasetNames, out batchNote);
                    if (problems.Count > 0)
                    {
                        foreach (var problem in problems)
                        {
                            log("自检： " + problem);
                        }

                        throw new InvalidOperationException("包完整性自检未通过；请完整解压部署包。");
                    }

                    log(CheckSymbols.Pass + " 包完整性与基础数据自检通过：" + datasetNames.Count + "个数据集" + batchNote + "。");
                });

                // 步骤 3/13：前后端落位——独立部署目录启用时把 backend/frontend 复制到部署目录（幂等）；
                // 同域运行零动作。真正的残留防护由下一步配置层"已存在不覆盖"承担（v3 实锤口径）。
                this.RunStep(journal, selectedSteps, 3, () =>
                {
                    HlyyDeployStaging.Materialize(options, log);
                }, options.DryRun, "干跑预览：将把 backend/frontend 落位到部署目录（同域则无动作）");

                // 步骤 4/13：生成运行配置——appsettings + Configuration 全套模板渲染（JWT 密钥按次生成）；
                // Database.json 态随"跳过数据库初始化"走：勾选=直接生产态（用户声明库已就绪），
                // 未勾选=维护窗口态（随后续初始化步骤建满基线后由引导器切生产态）。
                this.RunStep(journal, selectedSteps, 4, () =>
                {
                    HlyyConfigGenerator.Generate(options, dbTypeText, connectionString, !options.SkipDatabaseInit, log);
                }, options.DryRun, "干跑预览：将渲染 appsettings 与 Configuration 全套配置（目标已存在自动备份后覆盖）");

                // 步骤 5/13：连接串环境变量持久化（进程级 + 机器级；Database.json 已在步骤 4 写入同值兜底）。
                this.RunStep(journal, selectedSteps, 5, () =>
                {
                    MachineEnvironment.PersistRuntimeConnectionString(options, log);
                    if (options.PersistDbEnvironmentToMachine)
                    {
                        MachineEnvironment.PersistPasswordOnly(log);
                    }
                }, options.DryRun, "干跑预览：将按表单参数持久化连接串环境变量（值含密码不回显）");

                // 步骤 6/13：空库门禁 + 维护模式初始化 + Production 探活——目标必须为空库，
                // 维护后端建满基线表后停止，切生产态再以真实 Production 配置试启动验证安全门禁。
                this.RunStep(journal, selectedSteps, 6, () =>
                {
                    HlyySchemaBootstrap.Run(options, dbTypeText, connectionString, options.BackendPort, log);
                }, options.SkipDatabaseInit || options.DryRun,
                    options.SkipDatabaseInit ? "-SkipDatabaseInit：跳过数据库初始化" : "干跑预览：将按空库门禁执行维护初始化并做 Production 探活");

                // 步骤 7/13：基础数据导入——解包冻结目录逐数据集导入目录准备区并做行数/摘要核对；
                // 未勾选任何数据集时跳过（后续可在系统内补导）。
                var datasets = options.SelectedCatalogDatasets;
                this.RunStep(journal, selectedSteps, 7, () =>
                {
                    HlyyCatalogImporter.Import(options, dbTypeText, connectionString, datasets, log);
                }, options.DryRun || datasets == null || datasets.Count == 0,
                    options.DryRun
                        ? "干跑预览：将解包目录数据并导入勾选的基础数据集"
                        : "未勾选任何数据集：基础数据导入跳过（可稍后在系统内补导）");

                // 步骤 8/13：运行时与 ANCM 预检（IIS 缺件时让文件改动白做之前先拦下）。
                this.RunStep(journal, selectedSteps, 8, () =>
                {
                    IisDeployer.CheckAspNetCoreRuntimeAvailable(options.DryRun, log);
                    IisDeployer.CheckAspNetCoreModuleInstalled(options.DryRun, log);
                }, options.SkipRuntimeChecks, "-SkipRuntimeChecks");

                // 步骤 9/13：IIS 变更编排（appcmd 幂等：应用池 + 站点 + 环境变量 + 启停硬校验）。
                this.RunStep(journal, selectedSteps, 9, () =>
                {
                    new IisDeployer().DeployBackendSites(options, log);
                }, options.DryRun, "干跑预览：将创建/更新应用池与站点（见上方计划）");
                if (options.DryRun)
                {
                    IisDeployer.PreviewSitePlan(options, log);
                }

                // 步骤 10/13：挂载前端到机器现有 nginx（备份原配置，失败自动回滚）。
                var nginxPrefix = "（未启用或干跑预览）";
                this.RunStep(journal, selectedSteps, 10, () =>
                {
                    var nginxInstall = new NginxMounter { ConfirmAction = confirmAction }.MountFrontend(options, log);
                    if (nginxInstall == null)
                    {
                        throw new SkipStepException("干跑预览不改动 nginx");
                    }

                    nginxPrefix = nginxInstall.Prefix;
                }, options.SkipNginx, "-SkipNginx：前端挂载跳过");

                // 步骤 11/13：可选防火墙放行。
                this.RunStep(journal, selectedSteps, 11, () =>
                {
                    if (options.DryRun)
                    {
                        FirewallOpener.PreviewOpenPorts(options.NginxListenPort, options.BackendPort, log);
                        throw new SkipStepException("干跑预览：将放行 TCP " + options.NginxListenPort + " 与 " + options.BackendPort);
                    }

                    FirewallOpener.OpenPorts(options.NginxListenPort, options.BackendPort, log);
                }, !options.OpenFirewallPorts, "未勾选防火墙放行");

                // 步骤 12~13/13：交付验证——后端接口 + 前端页面与静态资源全 200。
                this.RunStep(journal, selectedSteps, 12, () =>
                {
                    DeploymentVerifier.VerifyBackend(options.BackendPort, options.BackendPhysicalPath, log);
                }, options.DryRun, "干跑预览不执行交付验证");

                this.RunStep(journal, selectedSteps, 13, () =>
                {
                    DeploymentVerifier.VerifyFrontendDelivery(options.NginxListenPort, log);
                }, options.DryRun || options.SkipNginx, options.DryRun ? "干跑预览不执行交付验证" : "已跳过 nginx，前端恒由 nginx 托管仅验后端");

                // 阶段尾：访问摘要 + 台账结论。
                this.WriteStartSummary(options, nginxPrefix, log);
                journal.RecordResult(true, selectedSteps == null ? "全部步骤完成，交付验证通过" : "勾选步骤执行完成");
            }
            catch (Exception ex)
            {
                journal.RecordResult(false, ex.Message);
                throw;
            }
        }

        /// <summary>跳步信号：RunStep 的动作体内部因干跑等理由要转记 SKIPPED 时抛出，由 RunStep 捕获落地。</summary>
        internal sealed class SkipStepException : Exception
        {
            /// <summary>跳过原因。</summary>
            public string Reason { get; }

            /// <summary>构造跳步信号：携带给台账展示的跳过原因文案（如“干跑预览不改动 nginx”）。</summary>
            /// <param name="reason">跳过原因。</param>
            public SkipStepException(string reason)
                : base(reason)
            {
                this.Reason = reason;
            }
        }

        /// <summary>
        /// 执行单个部署步骤并落台账：未勾选本次执行（selectedSteps 指定子集时）记 SKIPPED 不执行；
        /// 跳过条件命中记 SKIPPED；动作体抛 SkipStepException 转记 SKIPPED（干跑预览场景）；正常完成
        /// 记 DONE（含耗时秒）；异常记 FAILED（错误摘要）后原样上抛。步骤名取 StepNames 单一来源。
        /// </summary>
        /// <param name="journal">部署步骤台账。</param>
        /// <param name="selectedSteps">本次执行集合（null=全部）。</param>
        /// <param name="stepNo">步骤序号（1 起）。</param>
        /// <param name="body">步骤动作。</param>
        /// <param name="skipWhen">跳过条件；命中即记 SKIPPED 不执行动作。</param>
        /// <param name="skipReason">跳过原因文案。</param>
        private void RunStep(
            DeploymentStepJournal journal,
            HashSet<int> selectedSteps,
            int stepNo,
            Action body,
            bool skipWhen = false,
            string skipReason = null)
        {
            var name = StepNames[stepNo - 1];

            // 未勾选本次执行：记 SKIPPED 落台账（用户手动续跑语义——按上次部署成果跳过）。
            if (selectedSteps != null && !selectedSteps.Contains(stepNo))
            {
                journal.RecordSkipped(stepNo, name, "未勾选本次执行");
                return;
            }

            if (skipWhen)
            {
                journal.RecordSkipped(stepNo, name, skipReason);
                return;
            }

            journal.RecordRunning(stepNo, name);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                body();
            }
            catch (SkipStepException skip)
            {
                journal.RecordSkipped(stepNo, name, skip.Reason);
                return;
            }
            catch (Exception ex)
            {
                journal.RecordFailed(stepNo, name, ex.Message);
                throw;
            }

            journal.RecordDone(stepNo, name, clock.Elapsed.TotalSeconds);
        }

        /// <summary>
        /// 部署后端 IIS 站点与数据库：产物校验 → web.config 归一化 → 机器级环境变量持久化 →
        /// 可选数据库初始化 → 运行时/ANCM 预检 → 幂等编排应用池与站点；步骤 2~6 经台账记录；
        /// 干跑模式只打印计划。语义与 Deploy-ReportCenterIis.ps1 主流程一致（前端站点恒由 nginx 托管）。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="journal">部署步骤台账。</param>
        /// <param name="selectedSteps">本次执行集合（null=全部）。</param>
        /// <param name="log">部署日志回调。</param>
        private void DeployBackend(DeploymentOptions options, DeploymentStepJournal journal, HashSet<int> selectedSteps, Action<string> log)
        {
            // 阶段零：Oracle 初始化的三个必填项提前拦下，避免到初始化深处才报错。
            if (!options.SkipDatabaseInit && options.DbType == ReportDatabaseType.Oracle)
            {
                if (string.IsNullOrWhiteSpace(options.OracleHostName))
                {
                    throw new InvalidOperationException("DbType=Oracle 时必须在表单提供 Oracle 监听主机。");
                }

                if (string.IsNullOrWhiteSpace(options.ServiceName))
                {
                    throw new InvalidOperationException("DbType=Oracle 时必须在表单提供 Oracle 服务名。");
                }

                if (string.IsNullOrWhiteSpace(options.OracleAdminUser))
                {
                    throw new InvalidOperationException("DbType=Oracle 时必须在表单提供 Oracle 管理员账号。");
                }
            }

            // 步骤 2/10：web.config 归一化落盘，覆盖发布产物中的 VS 占位符（干跑只打印计划）。
            this.RunStep(journal, selectedSteps, 2, () =>
            {
                IisDeployer.WriteBackendWebConfig(options.BackendPhysicalPath, options.EnableStdoutLog, "InProcess", log);
                log("==> 已写入 web.config（InProcess，stdoutLog=" + (options.EnableStdoutLog ? "True" : "False") + "）。");
            }, options.DryRun, "干跑预览：将写入 web.config（InProcess，stdoutLog=" + (options.EnableStdoutLog ? "True" : "False") + "）");

            // 步骤 3/10：数据库运行时环境。连接串恒按表单参数构建并持久化为机器级（真实部署不依赖勾选），
            // 并同步写进包内后端 Database.json——环境变量通道失效（老 WAS 快照/appcmd 拒写）时后端按
            // 此文件连库兜底（2026-11-17/11-18 现场两轮“部署成功但接口无响应”的联合根因）；
            // 密码环境变量按表单勾选追加持久化。
            this.RunStep(journal, selectedSteps, 3, () =>
            {
                MachineEnvironment.PersistRuntimeConnectionString(options, log);
                if (options.PersistDbEnvironmentToMachine)
                {
                    MachineEnvironment.PersistPasswordOnly(log);
                }

                DatabaseConfigFileSync.SyncRuntimeDatabaseJson(options, log);
            }, options.DryRun, "干跑预览：将按表单参数持久化连接串环境变量并同步后端 Database.json（值含密码不回显）");

            // 步骤 4/10：数据库初始化（SqlServer 建库+T-SQL 升级；Oracle/MySql 统一初始化；幂等可续跑）。
            this.RunStep(journal, selectedSteps, 4, () =>
            {
                new DatabaseBootstrapper().Initialize(options, log);
            }, options.SkipDatabaseInit || options.DryRun,
                options.SkipDatabaseInit ? "-SkipDatabaseInit：跳过数据库初始化" : "干跑预览：将按 DbType=" + options.DbType + " 初始化 " + options.DbServer + "," + options.DbPort + "/" + options.DbName);

            // 步骤 5/10：运行时与 ANCM 预检放最后一段只读校验，避免 IIS 缺件时前面的文件改动白做。
            this.RunStep(journal, selectedSteps, 5, () =>
            {
                IisDeployer.CheckAspNetCoreRuntimeAvailable(options.DryRun, log);
                IisDeployer.CheckAspNetCoreModuleInstalled(options.DryRun, log);
            }, options.SkipRuntimeChecks, "-SkipRuntimeChecks");

            // 步骤 6/10：IIS 变更编排；干跑模式跳过 IIS 管理组件加载也能给出完整计划与摘要。
            this.RunStep(journal, selectedSteps, 6, () =>
            {
                new IisDeployer().DeployBackendSites(options, log);
            }, options.DryRun, "干跑预览：将创建/更新应用池与站点（见上方计划）");

            // 干跑模式下补打 IIS 计划与摘要（真实部署由 DeployBackendSites 内部输出）。
            if (options.DryRun)
            {
                IisDeployer.PreviewSitePlan(options, log);
            }
        }

        /// <summary>
        /// 预检数据库凭据环境变量：初始化必需的凭据只允许来自环境变量，缺失时在改动任何东西前直接失败；
        /// Oracle 还需要 DBA 管理员密码来建 schema 用户。
        /// </summary>
        /// <param name="options">部署参数。</param>
        private static void AssertDatabaseCredentialReady(DeploymentOptions options)
        {
            if (options.SkipDatabaseInit)
            {
                return;
            }

            // 表单密码已在部署启动前写入进程环境变量；此处复核兜底（如调用方自行注入）。
            var password = Environment.GetEnvironmentVariable(MachineEnvironment.PasswordVariable, EnvironmentVariableTarget.Process);
            if (string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException(
                    "未设置环境变量 " + MachineEnvironment.PasswordVariable + "，数据库初始化拒绝继续。请在表单填写数据库登录密码（密码只经环境变量传递）。");
            }

            if (options.DbType == ReportDatabaseType.Oracle)
            {
                var oracleAdminVariable = ProductProfile.Current.OracleAdminPasswordVariable;
                if (string.IsNullOrEmpty(oracleAdminVariable)
                    || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(oracleAdminVariable)))
                {
                    throw new InvalidOperationException("未设置 " + (oracleAdminVariable ?? "Oracle 管理员密码变量（当前档案未配置）") + "，Oracle 建 schema 用户无法继续。");
                }
            }
        }

        /// <summary>
        /// 输出部署完成摘要：前端入口、后端 API 地址与人工核对项，文案与部署脚本 Write-StartSummary 一致。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="nginxPrefix">nginx 安装根（未启用或干跑时为占位文本）。</param>
        /// <param name="log">部署日志回调。</param>
        private void WriteStartSummary(DeploymentOptions options, string nginxPrefix, Action<string> log)
        {
            // 摘要按“前端入口、后端 API、数据库、核对项”四段输出；nginx 被跳过时后端 API 直接对外。
            log(string.Empty);
            log("================ " + ProductProfile.Current.ProductShortName + "部署摘要 ================");
            log("前端入口（nginx）  http://<本机IP>:" + options.NginxListenPort + "   （nginx：" + nginxPrefix + "）");
            if (!options.SkipNginx)
            {
                log("后端 API（IIS）    http://127.0.0.1:" + options.BackendPort + "/api  （经 nginx /api 反代对外）");
            }
            else
            {
                log("后端 API（IIS）    http://<本机IP>:" + options.BackendPort + "/api");
            }

            log("数据库（" + options.DbType + "）        " + options.DbServer + ":" + options.DbPort + "/" + options.DbName);
            log("核对项：浏览器打开前端首页；登录页正常出验证码说明后端连通；后端数据库连接优先读机器级 "
                + MachineEnvironment.ConnectionStringVariable + "，包内后端 Database.json 已同步同值兜底（均按表单参数写入）。");
        }
    }
}
