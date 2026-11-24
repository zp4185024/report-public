// <copyright file="IisDeployer.cs" company="hd-report-center">
// IIS 部署器：v2.0.4 起全部经 appcmd.exe（IIS 官方 CLI）实现 Deploy-ReportCenterIis.ps1 的应用池/站点幂等
// Ensure、启停顺序、web.config 归一化与 Hosting Bundle/ANCM 预检；彻底移除 Microsoft.Web.Administration 依赖。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Security.Principal;
    using System.Text;

    /// <summary>
    /// IIS 编排子系统：全部经 appcmd.exe（装了 IIS 必有，Process + 退出码行为全机器一致）实现——
    /// v2.0.4 起彻底移除 Microsoft.Web.Administration 依赖（7.9 在部分服务器存在无法远程调试的
    /// ConfigurationManager 静态初始化环境性故障）。覆盖部署链脚本中 Deploy-ReportCenterIis.ps1 的
    /// IIS 相关语义：幂等创建/校正应用池与站点（已存在只更新不删除）、按“启动池-回收后端池-启动站点”
    /// 顺序生效、web.config 文本与脚本逐字一致、运行时与 ANCM 预检文案一致、只读环境现状盘点。
    /// </summary>
    public sealed class IisDeployer
    {
        /// <summary>产品 IIS 命名关键字（产品档案）：环境检测按它匹配历史部署对象。</summary>
        private static string ReportCenterKeyword
        {
            get { return ProductProfile.Current.DeployKeyword; }
        }

        /// <summary>appcmd 输出解码编码缓存：系统 OEM 码页（中文系统 936/GBK），进程生命周期内只解析一次。</summary>
        private static readonly Encoding AppCmdOutputEncoding = ResolveOemEncoding();

        /// <summary>
        /// 环境现状检测（警告级，只读）：以 appcmd 清单核对既有报表中心站点/应用池/虚拟目录与后端端口
        /// 绑定冲突；appcmd 缺失或清单读取失败降级为警告，绝不中断检测流程。
        /// </summary>
        /// <param name="backendPort">后端端口，用于绑定冲突检测。</param>
        /// <param name="packageRoot">安装器所在包根，虚拟目录物理路径与之比对。</param>
        /// <param name="log">检测日志回调。</param>
        /// <returns>本次检测累计的警告数量。</returns>
        public int DetectEnvironmentStatus(int backendPort, string packageRoot, Action<string> log)
        {
            // 阶段一：以 appcmd.exe 存在性判定 IIS 管理能力；缺失属可继续的警告（部署路径会以明确错误终止）。
            if (!File.Exists(GetAppCmdPath()))
            {
                log(CheckSymbols.Warning + " IIS 未安装或管理工具缺失（未找到 appcmd.exe），后端站点无法创建；请先安装 IIS 角色再部署。");
                return 1;
            }

            // 阶段二：只读拉取站点/应用池/虚拟目录三份清单；任何一条失败都降级为统一警告，保证检测不中断。
            var siteResult = RunAppCmd("list site", log);
            var poolResult = RunAppCmd("list apppool", log);
            var vdirResult = RunAppCmd("list vdir", log);
            if (!IsAppCmdSuccess(siteResult) || !IsAppCmdSuccess(poolResult) || !IsAppCmdSuccess(vdirResult))
            {
                var failure = !IsAppCmdSuccess(siteResult)
                    ? DescribeAppCmdFailure(siteResult, "list site")
                    : !IsAppCmdSuccess(poolResult)
                        ? DescribeAppCmdFailure(poolResult, "list apppool")
                        : DescribeAppCmdFailure(vdirResult, "list vdir");
                log(CheckSymbols.Warning + " 无法读取 IIS 状态（appcmd 清单读取失败：" + failure
                    + "）。最常见原因是 WAS/W3SVC 服务未运行，请先执行 net start w3svc；"
                    + "再无法核对请人工在 IIS 管理器检查既有站点与应用池。");
                return 1;
            }

            // 阶段三：文本清单盘点（纯解析、无 IIS 依赖），命中条目已逐条写日志，这里只回收警告计数。
            int objectHits;
            return AnalyzeInventory(
                siteResult.StandardOutput,
                poolResult.StandardOutput,
                vdirResult.StandardOutput,
                backendPort,
                packageRoot,
                log,
                out objectHits);
        }

        /// <summary>
        /// 解析 appcmd 三份清单文本并盘点报表中心相关对象：站点/应用池按命名关键字、虚拟目录按物理路径
        /// （包根或关键字双重匹配）、其余站点按后端端口绑定冲突；命中与“首次部署现场”结论逐条写日志。
        /// 纯文本解析、无 IIS 依赖，internal 供本机降级冒烟直接以样本行驱动验证。
        /// </summary>
        /// <param name="siteLines">appcmd list site 输出行。</param>
        /// <param name="poolLines">appcmd list apppool 输出行。</param>
        /// <param name="vdirLines">appcmd list vdir 输出行。</param>
        /// <param name="backendPort">后端端口；非法值（&lt;1）不参与绑定比对。</param>
        /// <param name="packageRoot">安装器所在包根，虚拟目录物理路径与之比对。</param>
        /// <param name="log">检测日志回调。</param>
        /// <param name="objectHits">命中的报表中心相关对象数量，用于判断是否首次部署现场。</param>
        /// <returns>本次盘点累计的警告数量。</returns>
        internal static int AnalyzeInventory(
            System.Collections.Generic.List<string> siteLines,
            System.Collections.Generic.List<string> poolLines,
            System.Collections.Generic.List<string> vdirLines,
            int backendPort,
            string packageRoot,
            Action<string> log,
            out int objectHits)
        {
            var hits = 0;
            var warnings = 0;

            // 阶段一：站点盘点——名称含关键字视为上次部署遗留（覆盖式更新，不删除）；其余站点按
            // 后端端口绑定冲突告警（bindings:http/*:端口: 形态，按 ":端口:" 子串比对）。
            foreach (var line in siteLines)
            {
                var siteName = ExtractQuotedValue(line);
                if (siteName == null)
                {
                    continue;
                }

                if (siteName.IndexOf(ReportCenterKeyword, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    hits++;
                    warnings++;
                    var state = ExtractStateValue(line);
                    var stateHint = state == "Started" ? string.Empty : "；当前 state:" + state + "，部署完成阶段会自动尝试启动";
                    log(CheckSymbols.Warning + " 发现既有" + ProductProfile.Current.ProductShortName + "相关 IIS 站点：" + siteName + "（state:" + state + "）"
                        + "；重复部署为覆盖式更新（更新物理路径与绑定，不删除站点）" + stateHint + "。");
                }
                else if (backendPort >= 1 && backendPort <= 65535 && IsBindingOnPort(line, backendPort))
                {
                    warnings++;
                    log(CheckSymbols.Warning + " IIS 站点 " + siteName + " 已绑定后端端口 " + backendPort + "，请确认换端口或调整既有站点。");
                }
            }

            // 阶段二：应用池盘点——同名匹配即视为上次部署遗留，重复部署复用该池并校正为 No Managed Code。
            foreach (var line in poolLines)
            {
                var poolName = ExtractQuotedValue(line);
                if (poolName != null && poolName.IndexOf(ReportCenterKeyword, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    hits++;
                    warnings++;
                    log(CheckSymbols.Warning + " 发现既有" + ProductProfile.Current.ProductShortName + "相关应用池：" + poolName + "；重复部署复用该池。");
                }
            }

            // 阶段三：虚拟目录盘点——只看 physicalPath 属性值（站点名关键字已在阶段一计数，避免重复告警），
            // 包根路径与历史部署特征字双重匹配，兼容任意解压目录名。
            var packageRootLower = packageRoot.TrimEnd('\\').ToLowerInvariant().Replace('/', '\\');
            foreach (var line in vdirLines)
            {
                var physicalPath = ExtractNamedValue(line, "physicalPath:");
                if (physicalPath == null)
                {
                    continue;
                }

                var normalized = physicalPath.ToLowerInvariant().Replace('/', '\\');
                if (normalized.Contains(packageRootLower) || normalized.Contains(ReportCenterKeyword))
                {
                    hits++;
                    warnings++;
                    log(CheckSymbols.Warning + " 发现" + ProductProfile.Current.ProductShortName + "相关 IIS 虚拟目录：" + (ExtractQuotedValue(line) ?? "?") + " -> " + physicalPath + "（指向本包或历史部署路径）。");
                }
            }

            // 阶段四：汇总结论——全部未命中即视为首次部署现场。
            objectHits = hits;
            if (hits == 0)
            {
                log(CheckSymbols.Pass + " 未发现" + ProductProfile.Current.ProductShortName + "相关的 IIS 站点、应用池或虚拟目录（按首次部署处理）。");
            }

            return warnings;
        }

        /// <summary>
        /// 校验当前进程具备管理员令牌：IIS 站点/应用池、防火墙与机器级环境变量写入都依赖管理员权限；
        /// manifest 已声明 requireAdministrator，此处为双保险校验。
        /// </summary>
        /// <param name="log">部署日志回调。</param>
        public static void AssertAdministrator(Action<string> log)
        {
            // 使用 Windows 令牌角色判定：等价于部署链脚本 Assert-Administrator 的校验方式。
            var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
            {
                throw new InvalidOperationException("部署 IIS 站点需要管理员权限，请以管理员身份运行安装器后重试。");
            }

            log(CheckSymbols.Pass + " 已确认管理员权限。");
        }

        /// <summary>
        /// 幂等创建或校正应用池：appcmd 全量清单判存在性，缺失才 add；随后恒定 set managedRuntimeVersion:""
        /// 校正为 No Managed Code（ASP.NET Core 由 ANCM 托管），并恒定校正常驻设置（StartMode=AlwaysRunning、
        /// 空闲超时=0、定期回收间隔清零+仅固定 04:30 回收）——产品调度器是进程内库（Furion Schedule），
        /// 池按默认空闲 20 分钟回收会连坐夜间任务全停（康宁 2026-11-24 实证）。重复执行幂等，不重建池。
        /// </summary>
        /// <param name="name">应用池名。</param>
        /// <param name="log">部署日志回调。</param>
        public static void EnsureReportAppPool(string name, Action<string> log)
        {
            // 阶段一：存在性判定（全量 list 后按引号名解析，避免依赖 appcmd 过滤参数的版本差异）。
            var exists = InventoryContainsObject("list apppool", "APPPOOL", name, log);

            // 阶段二：缺失才新建；已存在只做属性校正，语义与 Ensure-ReportAppPool 一致。
            if (exists)
            {
                log("==> 应用池 " + name + " 已存在，校正托管版本为 No Managed Code。");
            }
            else
            {
                log("==> 创建应用池 " + name + "（No Managed Code）");
                EnsureAppCmdSucceeded(RunAppCmd("add apppool /name:" + QuoteArg(name), log), "add apppool " + name);
            }

            // 阶段三：恒定校正托管版本为空串（No Managed Code）；appcmd 即时提交，无需显式 Commit。
            EnsureAppCmdSucceeded(
                RunAppCmd("set apppool " + QuoteArg(name) + " /managedRuntimeVersion:\"\"", log),
                "set apppool " + name);

            // 阶段四：恒定校正常驻——调度器在进程里，进程必须 24 小时活；固定回收 04:30 避开 02:00-03:00 同步窗口。
            log("==> 校正应用池 " + name + " 常驻：AlwaysRunning / 空闲超时 0 / 仅 04:30 定时回收。");
            EnsureAppCmdSucceeded(
                RunAppCmd("set apppool " + QuoteArg(name) + " /startMode:AlwaysRunning", log),
                "set apppool startMode " + name);
            EnsureAppCmdSucceeded(
                RunAppCmd("set apppool " + QuoteArg(name) + " /processModel.idleTimeout:00:00:00", log),
                "set apppool idleTimeout " + name);
            EnsureAppCmdSucceeded(
                RunAppCmd("set apppool " + QuoteArg(name) + " /recycling.periodicRestart.time:00:00:00", log),
                "set apppool periodicRestart.time " + name);
            // 固定回收时间：先删后加保证重复执行幂等唯一；删除在条目不存在时报错属预期，不按失败拦截。
            RunAppCmd("set apppool " + QuoteArg(name) + " /-recycling.periodicRestart.schedule.[04:30:00]", log);
            EnsureAppCmdSucceeded(
                RunAppCmd("set apppool " + QuoteArg(name) + " /+recycling.periodicRestart.schedule.[04:30:00]", log),
                "set apppool periodicRestart.schedule " + name);
        }

        /// <summary>
        /// 幂等创建或更新站点：appcmd 全量清单判存在性——不存在时按参数新建（物理路径目录先落盘）并把根
        /// 应用挂到应用池；已存在时增量补缺失端口绑定（/ +bindings 不动其他绑定）、校正物理路径与应用池。
        /// </summary>
        /// <param name="name">站点名。</param>
        /// <param name="sitePhysicalPath">站点物理路径。</param>
        /// <param name="sitePort">HTTP 端口。</param>
        /// <param name="appPoolName">应用池名（调用方已确保存在）。</param>
        /// <param name="log">部署日志回调。</param>
        public static void EnsureReportSite(
            string name,
            string sitePhysicalPath,
            int sitePort,
            string appPoolName,
            Action<string> log)
        {
            // 阶段一：物理路径必须先存在，站点创建与 IIS 启动都不建目录。
            Directory.CreateDirectory(sitePhysicalPath);

            // 阶段二：存在性判定（全量 list site 后按引号名解析，绑定信息从命中行的 ":端口:" 子串比对）。
            var siteResult = RunAppCmd("list site", log);
            EnsureAppCmdSucceeded(siteResult, "list site");
            var siteLine = FindQuotedLine(siteResult, name);
            var exists = siteLine != null;

            // 阶段三：新建站点——绑定 http/*:端口:，并把根应用挂到调用方先建好的应用池上。
            if (!exists)
            {
                log("==> 创建站点 " + name + "（端口 " + sitePort + " -> " + sitePhysicalPath + "）");
                EnsureAppCmdSucceeded(
                    RunAppCmd(
                        "add site /name:" + QuoteArg(name)
                        + " /physicalPath:" + QuoteArg(sitePhysicalPath)
                        + " /bindings:" + QuoteArg("http/*:" + sitePort + ":"),
                        log),
                    "add site " + name);
                EnsureAppCmdSucceeded(
                    RunAppCmd("set app " + QuoteArg(name + "/") + " /applicationPool:" + QuoteArg(appPoolName), log),
                    "set app " + name + "/");
                EnsureSitePreloadEnabled(name, log);
                return;
            }

            // 阶段四：站点已存在——按需补缺失端口绑定（增量 /+bindings，保留其他协议/端口绑定不被破坏）。
            log("==> 站点 " + name + " 已存在，校正物理路径与端口 " + sitePort + "。");
            if (!IsBindingOnPort(siteLine, sitePort))
            {
                EnsureAppCmdSucceeded(
                    RunAppCmd(
                        "set site " + QuoteArg(name)
                        + " /+bindings.[protocol='http',bindingInformation='*:" + sitePort + ":']",
                        log),
                    "set site " + name + " 增补绑定");
            }

            // 阶段五：校正根虚拟目录物理路径与根应用的应用池，覆盖运维手动挪动目录或改池的历史现场。
            EnsureAppCmdSucceeded(
                RunAppCmd("set vdir " + QuoteArg(name + "/") + " /physicalPath:" + QuoteArg(sitePhysicalPath), log),
                "set vdir " + name + "/");
            EnsureAppCmdSucceeded(
                RunAppCmd("set app " + QuoteArg(name + "/") + " /applicationPool:" + QuoteArg(appPoolName), log),
                "set app " + name + "/");
            EnsureSitePreloadEnabled(name, log);
        }

        /// <summary>
        /// 恒定校正站点预加载已启用：配合应用池 AlwaysRunning，机器重启/池回收后无需等首个请求即拉起工作进程，
        /// 进程内调度器（数据同步任务、目录自动重匹配）不因无人访问而缺席。重复执行幂等。
        /// </summary>
        /// <param name="name">站点名。</param>
        /// <param name="log">部署日志回调。</param>
        private static void EnsureSitePreloadEnabled(string name, Action<string> log)
        {
            EnsureAppCmdSucceeded(
                RunAppCmd("set site " + QuoteArg(name) + " /applicationDefaults.preloadEnabled:True", log),
                "set site preloadEnabled " + name);
        }

        /// <summary>
        /// 启动应用池与站点并回收后端池：让新写入的 web.config 与环境变量立即生效；顺序与部署脚本一致
        /// （池未 Started 则 start -> 后端池 recycle -> 站点未 Started 则 start），appcmd 即时提交。
        /// </summary>
        /// <param name="backendPool">后端应用池名。</param>
        /// <param name="backendSite">后端站点名。</param>
        /// <param name="log">部署日志回调。</param>
        public static void StartDeployedSites(string backendPool, string backendSite, Action<string> log)
        {
            // 阶段一：确保后端应用池处于启动状态（本安装器恒由 nginx 托管前端，不编排前端池）。
            var poolResult = RunAppCmd("list apppool", log);
            EnsureAppCmdSucceeded(poolResult, "list apppool");
            if (FindQuotedLine(poolResult, backendPool) != null
                && !ContainsStateMarker(FindQuotedLine(poolResult, backendPool), "state:Started"))
            {
                log("==> 启动应用池 " + backendPool + "（当前未处于 Started 状态）。");
                EnsureAppCmdSucceeded(RunAppCmd("start apppool " + QuoteArg(backendPool), log), "start apppool " + backendPool);
            }

            // 阶段二：后端池做一次 Recycle，确保新写入的 web.config / 环境变量被工作进程重新加载；
            // 站点未处于 Started 状态则启动。appcmd 即时提交，无需显式 Commit。
            var siteResult = RunAppCmd("list site", log);
            EnsureAppCmdSucceeded(siteResult, "list site");
            var siteLine = FindQuotedLine(siteResult, backendSite);
            if (siteLine == null)
            {
                throw new InvalidOperationException("站点 " + backendSite + " 不存在（appcmd list site 未命中），无法启动；请先完成站点创建。");
            }

            EnsureAppCmdSucceeded(RunAppCmd("recycle apppool " + QuoteArg(backendPool), log), "recycle apppool " + backendPool);
            log("==> 已回收应用池 " + backendPool + " 以加载最新配置。");
            if (!ContainsStateMarker(siteLine, "state:Started"))
            {
                EnsureAppCmdSucceeded(RunAppCmd("start site " + QuoteArg(backendSite), log), "start site " + backendSite);
                log("==> 已启动站点 " + backendSite + "。");
            }

            // 阶段三：回读做 Started 硬校验，堵“配置层成功、运行层无服务”的假成功（2026-11-17 现场：
            // 站点被手工竞争站抢端口后 state 长期偏离 Started，交付验证才以 HTTP -1 暴露）。失败即抛错并
            // 点名两大常见原因：WAS/W3SVC 未运行、同端口被其他站点/程序占用。
            var finalSiteResult = RunAppCmd("list site", log);
            EnsureAppCmdSucceeded(finalSiteResult, "list site");
            var finalSiteLine = FindQuotedLine(finalSiteResult, backendSite);
            if (finalSiteLine == null || !ContainsStateMarker(finalSiteLine, "state:Started"))
            {
                throw new InvalidOperationException(
                    "站点 " + backendSite + " 未处于 Started 状态（state:" + ExtractStateValue(finalSiteLine) + "）。常见原因："
                    + "①WAS/W3SVC 服务未运行——请执行 net start w3svc（iisreset 在未装 IISADMIN 服务的机器上会拒绝访问）；"
                    + "②同端口被其他 IIS 站点或程序占用——请用 appcmd list site 核对绑定、netstat -ano -p tcp 查端口归属。"
                    + "处置后重跑部署即可（幂等）。");
            }
        }

        /// <summary>提取 appcmd 清单行内的 state: 属性值（如 Started/Stopped/Unknown）：行内无该属性或值为空
        /// 一律返回 "?"，供错误与警告文案如实呈现状态而不断言。</summary>
        /// <param name="line">清单行原文，可为 null。</param>
        /// <returns>状态值文本。</returns>
        internal static string ExtractStateValue(string line)
        {
            var state = ExtractNamedValue(line, "state:");
            return string.IsNullOrEmpty(state) ? "?" : state;
        }

        /// <summary>
        /// 环境检测：以 sc query 核对 WAS 与 W3SVC 运行态——服务停止时部署链 appcmd 会全列表静默失败
        /// （2026-11-17 现场 15:44 实锤），提前点名并给出修复命令；只读检测，返回警告数量。
        /// </summary>
        /// <param name="log">检测日志回调。</param>
        /// <returns>本次检测累计的警告数量。</returns>
        public int DetectIisServiceStates(Action<string> log)
        {
            // 阶段一：逐个查询服务状态；解析失败按“未知”处理并入警告，绝不因 sc 解析失败中断检测。
            var notRunning = new List<string>();
            foreach (var serviceName in new[] { "WAS", "W3SVC" })
            {
                var state = QueryServiceState(serviceName, log);
                if (string.Equals(state, "RUNNING", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                notRunning.Add(serviceName + "（state:" + (state ?? "未知") + "）");
            }

            // 阶段二：有服务未运行即给警告与修复命令；全部运行中输出通过行。
            if (notRunning.Count > 0)
            {
                log(CheckSymbols.Warning + " IIS 服务未完全运行：" + string.Join("、", notRunning)
                    + "——站点无法启动、appcmd 全列表会失败；请先执行 net start w3svc（自动带上 WAS）再部署。");
                return 1;
            }

            log(CheckSymbols.Pass + " IIS 服务（WAS/W3SVC）运行中。");
            return 0;
        }

        /// <summary>查询一个 Windows 服务的运行态：sc query 输出按 STATE 行取末尾状态词；命令失败、
        /// 服务不存在或解析失败返回 null（调用方按未知处理）。</summary>
        /// <param name="serviceName">服务名（WAS / W3SVC）。</param>
        /// <param name="log">检测日志回调。</param>
        /// <returns>状态词（如 RUNNING/STOPPED）；不可知返回 null。</returns>
        private static string QueryServiceState(string serviceName, Action<string> log)
        {
            // 服务查询输出按系统 OEM 码页解码（与 appcmd 同一套路），15 秒超时防现场卡死。
            var result = ProcessRunner.Run("sc.exe", "query " + serviceName, null, log, 15000, AppCmdOutputEncoding);
            if (!result.ExitCode.HasValue || result.ExitCode.Value != 0)
            {
                return null;
            }

            foreach (var line in result.StandardOutput)
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("STATE", StringComparison.OrdinalIgnoreCase))
                {
                    // 形如 “STATE : 4  RUNNING”，状态词在行尾，取最后一个空格之后的内容。
                    var lastSpace = trimmed.LastIndexOf(' ');
                    return lastSpace >= 0 ? trimmed.Substring(lastSpace + 1).Trim() : null;
                }
            }

            return null;
        }

        /// <summary>
        /// 生成后端 web.config 全文：与 Deploy-ReportCenterIis.ps1 的 here-string 逐字一致（LF 行内换行），
        /// 文件级写入再由 WriteBackendWebConfig 统一补 BOM 与末尾换行，保证与 PS 产物逐字节相同。
        /// </summary>
        /// <param name="stdoutLogEnabled">是否打开 ANCM stdout 日志（True/False 首字母大写）。</param>
        /// <param name="hostingModel">托管模型小写取值：inprocess 或 outofprocess。</param>
        /// <returns>web.config 全文（不含 BOM，末尾不含换行）。</returns>
        public static string NewBackendWebConfigContent(bool stdoutLogEnabled, string hostingModel)
        {
            // 行清单与 PS here-string 逐行对应；stdoutLogEnabled 沿用 bool 的 True/False 首字母大写形态。
            var lines = new[]
            {
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
                "<configuration>",
                "  <system.webServer>",
                "    <security>",
                "      <requestFiltering>",
                "        <!-- 放宽请求体到 1GB，配合大数据量 Excel 导出与模板导入场景 -->",
                "        <requestLimits maxAllowedContentLength=\"1073741824\" maxQueryString=\"1073741824\" />",
                "      </requestFiltering>",
                "    </security>",
                "    <handlers>",
                "      <add name=\"aspNetCore\" path=\"*\" verb=\"*\" modules=\"AspNetCoreModuleV2\" resourceType=\"Unspecified\" />",
                "    </handlers>",
                "    <aspNetCore processPath=\"dotnet\" arguments=\".\\Admin.NET.Web.Entry.dll\" stdoutLogEnabled=\"" + (stdoutLogEnabled ? "True" : "False") + "\" stdoutLogFile=\".\\logs\\stdout\" hostingModel=\"" + hostingModel + "\" />",
                "  </system.webServer>",
                "</configuration>"
            };

            // PS here-string 不含末尾换行，行间统一 LF；写盘时再按 Set-Content 语义补末尾 CRLF。
            return string.Join("\n", lines);
        }

        /// <summary>
        /// 把归一化后的 web.config 写入后端目录并准备 stdout 日志目录：UTF-8 带 BOM + 内容后补 CRLF，
        /// 与部署脚本 Set-Content -Encoding UTF8 的字节产物完全一致；ANCM 不会自建日志目录，缺目录会静默不写。
        /// </summary>
        /// <param name="backendPath">后端站点物理路径。</param>
        /// <param name="stdoutLogEnabled">是否打开 stdout 日志。</param>
        /// <param name="hostingModel">托管模型（InProcess/OutOfProcess）。</param>
        /// <param name="log">部署日志回调。</param>
        public static void WriteBackendWebConfig(string backendPath, bool stdoutLogEnabled, string hostingModel, Action<string> log)
        {
            // 阶段一：发布目录可能被运维手动挪动过，写入前确保目录存在。
            Directory.CreateDirectory(backendPath);

            // 阶段二：按 PS 5.1 Set-Content -Encoding UTF8 的字节语义写盘：UTF-8 BOM + 内容 + 末尾 CRLF。
            var content = NewBackendWebConfigContent(stdoutLogEnabled, hostingModel == "InProcess" ? "inprocess" : "outofprocess");
            File.WriteAllText(
                Path.Combine(backendPath, "web.config"),
                content + "\r\n",
                new UTF8Encoding(true));

            // 阶段三：stdout 日志目录先行创建，避免 ANCM 因目录缺失静默不写日志。
            Directory.CreateDirectory(Path.Combine(backendPath, "logs"));
        }

        /// <summary>
        /// 预检 .NET 8 ASP.NET Core 运行时已随 Hosting Bundle 安装：dotnet --list-runtimes 输出按
        /// Microsoft.AspNetCore.App 8.x 匹配；干跑模式失败降级为提示，实跑模式直接抛错。
        /// </summary>
        /// <param name="dryRun">干跑预览模式。</param>
        /// <param name="log">部署日志回调。</param>
        public static void CheckAspNetCoreRuntimeAvailable(bool dryRun, Action<string> log)
        {
            // 阶段一：执行 dotnet --list-runtimes（走 PATH，与部署脚本 & dotnet 语义一致）。
            var result = ProcessRunner.Run("dotnet.exe", "--list-runtimes", null, null, 30000);
            if (!result.ExitCode.HasValue || result.ExitCode.Value != 0)
            {
                if (dryRun)
                {
                    log("[干跑预览] 无法执行 dotnet --list-runtimes；实跑将在此失败，请先安装 .NET 8 ASP.NET Core Hosting Bundle。");
                    return;
                }

                throw new InvalidOperationException("无法执行 dotnet --list-runtimes，请先安装 .NET 8 ASP.NET Core Hosting Bundle。");
            }

            // 阶段二：按正则语义匹配 Microsoft.AspNetCore.App 8.x 行，与部署脚本 -match 判定一致。
            var matched = false;
            foreach (var line in result.StandardOutput)
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(line, @"Microsoft\.AspNetCore\.App\s+8\."))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                if (dryRun)
                {
                    log("[干跑预览] 未检测到 Microsoft.AspNetCore.App 8.x 运行时；实跑将在此失败，请先安装 .NET 8 ASP.NET Core Hosting Bundle。");
                    return;
                }

                throw new InvalidOperationException("未检测到 Microsoft.AspNetCore.App 8.x 运行时，请安装 .NET 8 ASP.NET Core Hosting Bundle 后重试。");
            }

            log(CheckSymbols.Pass + " 已检测到 Microsoft.AspNetCore.App 8.x 运行时。");
        }

        /// <summary>
        /// 预检 IIS 的 ASP.NET Core Module V2 已注册：先核对 ANCM V2 本体（现代 Hosting Bundle 与独立
        /// ANCM 安装均落位 Program Files\IIS\Asp.Net Core Module\V2\aspnetcorev2.dll；V1 时代的
        /// inetsrv\aspnetcore.dll 新版 bundle 不再写入，仅作旧式安装兜底），再扫描 applicationHost.config
        /// 的处理程序注册；干跑模式降级为提示。修复指引含原因分析与包内安装包修复命令。
        /// </summary>
        /// <param name="dryRun">干跑预览模式。</param>
        /// <param name="log">部署日志回调。</param>
        public static void CheckAspNetCoreModuleInstalled(bool dryRun, Action<string> log)
        {
            // 形态一：ANCM V2 本体存在性。V2 现代路径优先，inetsrv 下的 V1 遗留路径兜底。
            var ancmV2Dll = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IIS", "Asp.Net Core Module", "V2", "aspnetcorev2.dll");
            var ancmLegacyDll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "inetsrv", "aspnetcore.dll");
            if (!File.Exists(ancmV2Dll) && !File.Exists(ancmLegacyDll))
            {
                if (dryRun)
                {
                    log("[干跑预览] 未找到 ASP.NET Core Module V2（" + ancmV2Dll + "）；实跑将在此失败：" + BuildAncmRepairHint());
                    return;
                }

                throw new InvalidOperationException("未找到 ASP.NET Core Module V2（" + ancmV2Dll + "）。" + BuildAncmRepairHint());
            }

            // 形态二：applicationHost.config 必须注册 AspNetCoreModuleV2 处理程序映射，缺了会导致 500.19。
            var hostConfig = GetApplicationHostConfigPath();
            if (File.Exists(hostConfig) && !File.ReadAllText(hostConfig).Contains("AspNetCoreModuleV2"))
            {
                if (dryRun)
                {
                    log("[干跑预览] applicationHost.config 未注册 AspNetCoreModuleV2；实跑将在此失败：请按修复指引重装 Hosting Bundle 后 iisreset。");
                    return;
                }

                throw new InvalidOperationException("applicationHost.config 未注册 AspNetCoreModuleV2。" + BuildAncmRepairHint());
            }

            log(CheckSymbols.Pass + " ASP.NET Core Module V2 已注册。");
        }

        /// <summary>
        /// 构造 ANCM 缺失的修复指引：.NET 运行时已在而 ANCM 缺失，多因 Hosting Bundle 先于 IIS 安装
        /// （当时 IIS 不存在，ANCM 组件无处注册），需在 IIS 就位后用 Hosting 安装包执行 /repair 修复；
        /// 找到部署包 runtime 目录内的安装包时直接给出完整路径，现场可照抄执行。
        /// </summary>
        /// <returns>含原因与修复命令的指引文本。</returns>
        private static string BuildAncmRepairHint()
        {
            var installerPath = TryFindPackageHostingInstaller();
            var installerText = installerPath == null
                ? "部署包 runtime 目录下的 dotnet-hosting-8.0.*-win.exe"
                : installerPath;
            return "常见原因：Hosting Bundle 安装在 IIS 就位之前（此前只装过运行时同理）。"
                + "请在管理员窗口执行修复安装：" + installerText + " /repair /quiet /norestart"
                + "（若提示尚未安装则改用 /install /quiet /norestart），完成后执行 iisreset 再重新部署。";
        }

        /// <summary>
        /// 在部署包 runtime 目录中查找 Hosting Bundle 安装包（dotnet-hosting-8.0.*-win.exe）：
        /// ANCM 缺失的修复指引需要现场可直接执行的安装包路径；目录缺失、无匹配或路径含非法字符时
        /// 返回 null（服务器启动路径可能含历史遗留的非法字符，查找失败不得影响主流程报错）。
        /// </summary>
        /// <returns>匹配到的安装包完整路径；未找到为 null。</returns>
        private static string TryFindPackageHostingInstaller()
        {
            try
            {
                var runtimeDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime");
                if (!Directory.Exists(runtimeDir))
                {
                    return null;
                }

                var matches = Directory.GetFiles(runtimeDir, "dotnet-hosting-8.0.*-win.exe");
                return matches.Length > 0 ? matches[0] : null;
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        /// <summary>
        /// 干跑预览的 IIS 计划输出：只打印将要创建/更新的应用池与站点，不做任何变更，
        /// 与部署脚本 WhatIf 计划分支对齐；随后输出部署摘要。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="log">部署日志回调。</param>
        public static void PreviewSitePlan(DeploymentOptions options, Action<string> log)
        {
            // 计划文案与 PS WhatIf 分支一致：本安装器恒跳过前端站点（由 nginx 托管）。
            log("[干跑预览] 将创建/更新应用池与站点：");
            log("[干跑预览]   AppPool " + ProductProfile.Current.BackendSiteName + " + Site " + ProductProfile.Current.BackendSiteName + "(" + options.BackendPort + ")（前端站点跳过：-SkipFrontendSite）");
            WriteDeploySummary(options, log);
        }

        /// <summary>
        /// 输出 IIS 部署结果摘要：站点地址、物理路径与后续人工核对项，文案与部署脚本一致。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="log">部署日志回调。</param>
        public static void WriteDeploySummary(DeploymentOptions options, Action<string> log)
        {
            // 摘要固定四段：分隔线、后端站点行、前端托管说明、核对项；nginx 托管前端时前端 IIS 不编排。
            log(string.Empty);
            log("================ IIS 部署摘要 ================");
            log("后端站点 " + ProductProfile.Current.BackendSiteName + "  http://*:" + options.BackendPort + "  ->  " + options.BackendPhysicalPath);
            log("前端由 nginx 托管（-SkipFrontendSite），本次未编排前端 IIS 站点。");
            log("后续核对：浏览器访问前端首页；调用 " + ProductProfile.Current.BackendProbePath + " 验证后端连通；检查 "
                + ProductProfile.Current.EnvVarSummaryLabel + " 环境变量已对应用池生效。");
        }

        /// <summary>
        /// 执行后端站点部署：管理员校验 → 幂等编排应用池与站点 → 端口独占预检 → 应用池数据库环境变量 →
        /// 启停生效（含 Started 硬校验）→ 摘要；全程经 appcmd.exe，每条命令即时提交，任一步失败立即抛错终止。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="log">部署日志回调。</param>
        public void DeployBackendSites(DeploymentOptions options, Action<string> log)
        {
            // 阶段一：IIS 变更依赖管理员令牌，先校验再触碰配置。
            AssertAdministrator(log);

            // 阶段二：确认 appcmd 就位并按“池 -> 端口独占 -> 站点 -> 数据库环境变量 -> 启停”顺序幂等编排。
            log("==> 加载 IIS 管理工具（" + GetAppCmdPath() + "）。");
            EnsureReportAppPool(ProductProfile.Current.BackendSiteName, log);
            AssertBackendPortExclusive(options.BackendPort, log);
            EnsureReportSite(ProductProfile.Current.BackendSiteName, options.BackendPhysicalPath, options.BackendPort, ProductProfile.Current.BackendSiteName, log);
            EnsurePoolDatabaseEnvironment(options, log);
            StartDeployedSites(ProductProfile.Current.BackendSiteName, ProductProfile.Current.BackendSiteName, log);

            // 阶段三：输出摘要作为 IIS 环节的交付凭证。
            WriteDeploySummary(options, log);
        }

        /// <summary>
        /// 后端端口独占预检：扫描全部站点绑定，发现“其他站点也绑定后端端口且处于 Started”时直接抛错点名
        /// 冲突站——两个站点抢同一 HTTP 端口会让我们的站点 start 报 183 或端口上无真实服务（2026-11-17 现场
        /// 手工建站抢 5006 的实锤场景）；Stopped 的冲突站不阻断，仅警告提示保持停止或删除。
        /// </summary>
        /// <param name="backendPort">后端端口。</param>
        /// <param name="log">部署日志回调。</param>
        private static void AssertBackendPortExclusive(int backendPort, Action<string> log)
        {
            // 阶段一：拉全量站点清单，逐行按 ":端口:" 比对绑定并排除我们自己的站点。
            var result = RunAppCmd("list site", log);
            EnsureAppCmdSucceeded(result, "list site");
            var runningConflicts = new List<string>();
            var stoppedConflicts = new List<string>();
            foreach (var line in result.StandardOutput)
            {
                var siteName = ExtractQuotedValue(line);
                if (siteName == null
                    || string.Equals(siteName, ProductProfile.Current.BackendSiteName, StringComparison.OrdinalIgnoreCase)
                    || !IsBindingOnPort(line, backendPort))
                {
                    continue;
                }

                if (ContainsStateMarker(line, "state:Started"))
                {
                    runningConflicts.Add(siteName + "（state:Started）");
                }
                else
                {
                    stoppedConflicts.Add(siteName + "（state:" + ExtractStateValue(line) + "）");
                }
            }

            // 阶段二：运行中的冲突站必然抢不走端口，提前点名抛错，避免拖到 start 183 或交付验证 -1 才暴露。
            if (runningConflicts.Count > 0)
            {
                throw new InvalidOperationException(
                    "后端端口 " + backendPort + " 已被其他运行中的 IIS 站点绑定：" + string.Join("、", runningConflicts)
                    + "。两个站点绑定同一端口会导致本站点无法启动（退出码 183）或端口上无真实服务；"
                    + "请先在 IIS 中停止/删除冲突站点（或改绑其他端口），再重跑部署（幂等）。");
            }

            if (stoppedConflicts.Count > 0)
            {
                log("[警告] IIS 站点 " + string.Join("、", stoppedConflicts) + " 也绑定后端端口 " + backendPort
                    + "，当前未运行；建议删除或保持停止，否则其一旦启动会与本站点抢端口。");
            }
        }

        /// <summary>
        /// 给后端应用池写入数据库运行时环境变量（IIS 10+ 应用池级 environmentVariables，落在
        /// applicationHost.config）：w3wp 每次启动即注入，不需要重启 WAS 服务读机器级变量快照，也不随
        /// “持久化密码”勾选波动——2026-11-17 现场教训：后端拿不到连接串时回退包内 Database.json 的
        /// 开发占位值，必然连错库。连接串按表单参数实时构建、含密码，日志与回显一律脱敏。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="log">部署日志回调。</param>
        private static void EnsurePoolDatabaseEnvironment(DeploymentOptions options, Action<string> log)
        {
            // 阶段一：密码缺失时降级提示不抛错（跳过数据库初始化的更新部署可能未填），交由交付验证兜底；
            // 后端连接串以既有机器级变量与同步过的 Database.json 为准（步骤 3 已同步）。
            var password = Environment.GetEnvironmentVariable(MachineEnvironment.PasswordVariable, EnvironmentVariableTarget.Process);
            if (string.IsNullOrWhiteSpace(password))
            {
                log("[提示] 未提供数据库密码，跳过应用池连接串环境变量写入：后端连接串以既有机器级变量与"
                    + "同步过的 Database.json 为准；两者皆为开发占位值时接口会连库失败，请补填密码重跑部署。");
                return;
            }

            var connectionString = DatabaseBootstrapper.BuildRuntimeConnectionString(options, password);
            var poolName = ProductProfile.Current.BackendSiteName;

            // 阶段一·补：幂等清理同名旧变量——先探测再移除，避免重复部署时同名写入冲突，
            // 也保证上次部署残留的坏值（如被改写的连接串）不会继续存活。
            var existingConfig = RunAppCmd("list apppool " + QuoteArg(poolName) + " /config", log);
            if (IsAppCmdSuccess(existingConfig) && ContainsConfigMarker(existingConfig, MachineEnvironment.ConnectionStringVariable))
            {
                RemovePoolEnvironmentVariable(poolName, MachineEnvironment.ConnectionStringVariable, log);
            }

            // 阶段二：先按 appcmd 集合字面量转义形态写入（逗号/等号/单引号是集合定界符必须转义），随后回读
            // /config 做【全值精确比对】——2026-11-18 凌河现场实锤：个别 appcmd 不按转义解释时会把 \,
            // 原样存储，连接串被改成“主机\,端口”后被 SqlClient 当作 主机\实例名 走 SQL Browser 解析，
            // 应用启动挂满 120 秒报 HTTP 500.37。校验不过则移除后按未转义形态重写再校验。
            var escapedValue = EscapeAppCmdCollectionLiteral(connectionString);
            var storedValue = TryAddPoolEnvironmentVariableAndReadBack(
                poolName, MachineEnvironment.ConnectionStringVariable, escapedValue, log);
            if (!string.Equals(storedValue, connectionString, StringComparison.Ordinal))
            {
                log("[提示] 转义写入后回读全值与期望不一致（本机 appcmd 未按转义解释集合值），改用未转义形态重写。");
                RemovePoolEnvironmentVariable(poolName, MachineEnvironment.ConnectionStringVariable, log);
                storedValue = TryAddPoolEnvironmentVariableAndReadBack(
                    poolName, MachineEnvironment.ConnectionStringVariable, connectionString, log);
            }

            // 阶段三：两形态都校验不过时降级为警告并指路兜底通道（编排器恒已写入机器级连接串，且步骤 3
            // 已把表单连接串同步进包内 Database.json；本方法阶段一·补已移除应用池上的旧环境变量，应用池
            // 重启后 w3wp 读不到池级变量时会按“机器级变量 → Database.json”顺序兜底，不会拿到开发占位值）。
            // 仅当 WAS 快照里存有旧机器级变量时才需要重启 WAS 服务——该限制必须如实告知现场。
            if (!string.Equals(storedValue, connectionString, StringComparison.Ordinal))
            {
                log("[警告] 未能为应用池写入应用池级环境变量（" + MachineEnvironment.ConnectionStringVariable
                    + "：" + (storedValue == null ? "回读未读到该变量" : "回读值与期望不一致，已放弃以免连接串被改写")
                    + "）。已改走机器级环境变量与 Database.json 兜底通道（Database.json 已按表单参数同步同值）；"
                    + "若部署后接口无响应且机器级变量为新写入值，请执行 net stop was /y && net start w3svc"
                    + "（短暂中断本机全部 IIS 站点）后重跑部署。");
                return;
            }

            log("==> 已为应用池 " + poolName + " 写入数据库连接串环境变量（" + MachineEnvironment.ConnectionStringVariable
                + "，按表单参数构建、值含密码不回显；回读全值校验通过，随应用池启动注入，无需重启 WAS 服务）。");
        }

        /// <summary>写入应用池环境变量后立即回读 /config 提取存储值：用于全值精确比对，防转义形态被
        /// appcmd 原样存储造成连接串静默改写；变量不存在或读取失败返回 null。</summary>
        /// <param name="poolName">应用池名。</param>
        /// <param name="variableName">环境变量名。</param>
        /// <param name="value">待写入的环境变量值。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>回读到的存储值（已做 XML 反转义）；不可得返回 null。</returns>
        private static string TryAddPoolEnvironmentVariableAndReadBack(
            string poolName, string variableName, string value, Action<string> log)
        {
            // 阶段一：执行写入；失败直接返回 null（具体 appcmd 报错已由 ProcessRunner 落日志）。
            var addResult = RunAppCmd(
                "set apppool " + QuoteArg(poolName)
                + " /+environmentVariables.[name='" + variableName + "',value='" + value + "']",
                log);
            if (!IsAppCmdSuccess(addResult))
            {
                return null;
            }

            // 阶段二：回读 /config，找含目标变量名的配置行并提取 value 属性做 XML 反转义。
            var configResult = RunAppCmd("list apppool " + QuoteArg(poolName) + " /config", log);
            if (!IsAppCmdSuccess(configResult))
            {
                return null;
            }

            foreach (var line in configResult.StandardOutput)
            {
                if (line.IndexOf("name=\"" + variableName + "\"", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                var match = System.Text.RegularExpressions.Regex.Match(line, "value=\"([^\"]*)\"");
                return match.Success ? UnescapeXmlAttribute(match.Groups[1].Value) : null;
            }

            return null;
        }

        /// <summary>反转义 appcmd /config 输出（XML 属性形态）中的实体：quote/amp/lt/gt/apos 五种；
        /// 未知实体原样保留，避免误伤连接串里的特殊字符。</summary>
        /// <param name="text">XML 属性值文本。</param>
        /// <returns>反转义后的文本。</returns>
        private static string UnescapeXmlAttribute(string text)
        {
            return text
                .Replace("&quot;", "\"")
                .Replace("&apos;", "'")
                .Replace("&lt;", "<")
                .Replace("&gt;", ">")
                .Replace("&amp;", "&");
        }

        /// <summary>移除应用池上指定名称的环境变量：结果只落日志不抛错（调用方随后会重写并校验）。</summary>
        /// <param name="poolName">应用池名。</param>
        /// <param name="name">环境变量名。</param>
        /// <param name="log">部署日志回调。</param>
        private static void RemovePoolEnvironmentVariable(string poolName, string name, Action<string> log)
        {
            RunAppCmd("set apppool " + QuoteArg(poolName) + " /-environmentVariables.[name='" + name + "']", log);
        }

        /// <summary>转义 appcmd 集合字面量中的定界符：集合属性列表以逗号/等号/单引号定界，
        /// 连接串（如 Data Source=host,1433、含特殊字符密码）必须转义才能整串落在 value 里。</summary>
        /// <param name="value">原始值。</param>
        /// <returns>转义后的值。</returns>
        private static string EscapeAppCmdCollectionLiteral(string value)
        {
            return value
                .Replace("'", "\\'")
                .Replace("=", "\\=")
                .Replace(",", "\\,");
        }

        /// <summary>判定 appcmd /config 输出中是否包含指定标记（如环境变量名或连接串地址片段）：按行子串忽略大小写比对。</summary>
        /// <param name="result">appcmd /config 执行结果。</param>
        /// <param name="marker">待确认存在的标记。</param>
        /// <returns>true 表示配置输出中含该标记。</returns>
        private static bool ContainsConfigMarker(ProcessResult result, string marker)
        {
            foreach (var line in result.StandardOutput)
            {
                if (line.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>获取 appcmd.exe 完整路径：IIS 官方 CLI 固定位于 %windir%\System32\inetsrv，装了 IIS 必有。</summary>
        /// <returns>appcmd.exe 完整路径。</returns>
        private static string GetAppCmdPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "inetsrv", "appcmd.exe");
        }

        /// <summary>获取 applicationHost.config 的完整路径：IIS 安装探测与 ANCM 注册扫描共用。</summary>
        /// <returns>applicationHost.config 完整路径。</returns>
        private static string GetApplicationHostConfigPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "inetsrv", "config", "applicationHost.config");
        }

        /// <summary>
        /// 解析系统 OEM 码页编码（中文系统 936/GBK）：appcmd 经管道输出按 OEM 码页编码，UTF-8 直读中文必乱码；
        /// 码页未安装等异常回落系统默认 ANSI 编码，解析失败降级不崩。
        /// </summary>
        /// <returns>appcmd 输出解码用编码。</returns>
        private static Encoding ResolveOemEncoding()
        {
            try
            {
                return Encoding.GetEncoding((int)GetOemCP());
            }
            catch (Exception)
            {
                return Encoding.Default;
            }
        }

        /// <summary>kernel32 GetOEMCP：取系统 OEM 码页号（无控制台的 GUI 进程同样可用，属系统级设置）。</summary>
        /// <returns>OEM 码页标识符（如中文系统 936）。</returns>
        [DllImport("kernel32.dll")]
        private static extern uint GetOemCP();

        /// <summary>
        /// 经 ProcessRunner 执行一条 appcmd 命令：OEM 码页解码输出，30 秒超时防现场卡死；
        /// 命令行与退出码由 ProcessRunner 统一写入部署日志（[执行]/[退出码] 现有模式沿用）。
        /// </summary>
        /// <param name="arguments">appcmd 参数串。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>执行结果；appcmd 未能启动时退出码为 null。</returns>
        private static ProcessResult RunAppCmd(string arguments, Action<string> log)
        {
            return ProcessRunner.Run(GetAppCmdPath(), arguments, null, log, 30000, AppCmdOutputEncoding);
        }

        /// <summary>判定一条 appcmd 结果是否成功：进程已启动且退出码为 0（输出为空或 ERROR 文本都按失败论）。</summary>
        /// <param name="result">appcmd 执行结果。</param>
        /// <returns>true 表示成功。</returns>
        private static bool IsAppCmdSuccess(ProcessResult result)
        {
            return result.ExitCode.HasValue && result.ExitCode.Value == 0;
        }

        /// <summary>把一条失败的 appcmd 结果概括为短文本：未启动/退出码 + 首个错误行 + 退出码定向解读，
        /// 供警告与异常消息拼接；输出全空时补 WAS/W3SVC 未运行的常见解释，杜绝“只见退出码不见原因”。</summary>
        /// <param name="result">appcmd 执行结果。</param>
        /// <param name="commandName">命令名（用于日志定位是哪条命令失败）。</param>
        /// <returns>形如 “list site 退出码 5：ERROR ...（解读）” 的短文本。</returns>
        private static string DescribeAppCmdFailure(ProcessResult result, string commandName)
        {
            if (!result.ExitCode.HasValue)
            {
                return commandName + " 未能启动（appcmd.exe 缺失或被占用）";
            }

            var reason = SelectFirstErrorLine(result);
            return commandName + " 退出码 " + result.ExitCode.Value
                + (reason.Length > 0 ? "：" + reason : string.Empty)
                + DescribeExitCodeHint(result.ExitCode.Value, reason);
        }

        /// <summary>挑选 appcmd 两路输出中最具诊断价值的一行：优先含 ERROR 的行（appcmd 报错格式），
        /// 其次任一非空行；两路输出全空返回空串——服务未运行时 appcmd 常见静默失败，交给退出码解读兜底。</summary>
        /// <param name="result">appcmd 执行结果。</param>
        /// <returns>首个诊断行（已 Trim）；无可用行返回空串。</returns>
        private static string SelectFirstErrorLine(ProcessResult result)
        {
            foreach (var line in result.StandardError)
            {
                if (!string.IsNullOrWhiteSpace(line) && line.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return line.Trim();
                }
            }

            foreach (var line in result.StandardOutput)
            {
                if (!string.IsNullOrWhiteSpace(line) && line.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return line.Trim();
                }
            }

            foreach (var line in result.StandardError)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    return line.Trim();
                }
            }

            foreach (var line in result.StandardOutput)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    return line.Trim();
                }
            }

            return string.Empty;
        }

        /// <summary>按 appcmd 退出码与现场症状给出定向处置提示：183=端口/对象已存在冲突，1 且输出全空=
        /// WAS/W3SVC 服务未运行的典型静默失败；其余退出码不添加解读，避免误导。</summary>
        /// <param name="exitCode">appcmd 退出码。</param>
        /// <param name="reason">已提取的错误行（空表示输出全空）。</param>
        /// <returns>提示文本（含前后空格便于拼接）；无解读返回空串。</returns>
        private static string DescribeExitCodeHint(int exitCode, string reason)
        {
            if (exitCode == 183)
            {
                return "（退出码 183 = ERROR_ALREADY_EXISTS：最常见原因是同一 HTTP 端口已被其他 IIS 站点或程序占用，"
                    + "请用 appcmd list site 核对重复绑定后停止/删除冲突站点或更换端口）";
            }

            if (exitCode == 1 && reason.Length == 0)
            {
                return "（输出为空：最常见原因是 WAS/W3SVC 服务未运行，请先执行 net start w3svc 再重跑）";
            }

            return string.Empty;
        }

        /// <summary>断言一条 appcmd 结果成功：失败（未启动/退出码非零）抛 InvalidOperationException，部署路径立即终止。</summary>
        /// <param name="result">appcmd 执行结果。</param>
        /// <param name="action">动作描述（用于异常消息定位）。</param>
        private static void EnsureAppCmdSucceeded(ProcessResult result, string action)
        {
            if (IsAppCmdSuccess(result))
            {
                return;
            }

            throw new InvalidOperationException("appcmd 执行失败（" + DescribeAppCmdFailure(result, action) + "），请检查 IIS 角色与管理员权限。");
        }

        /// <summary>把 appcmd 标识符或路径包上双引号：站点名与物理路径可能含空格，统一加引号防命令行拆参。</summary>
        /// <param name="value">原始值。</param>
        /// <returns>带双引号的参数片段。</returns>
        private static string QuoteArg(string value)
        {
            return "\"" + value + "\"";
        }

        /// <summary>
        /// 判定 appcmd 清单中是否存在指定名称的对象：全量 list 后按行内首对双引号名解析比对
        /// （忽略大小写，IIS 对象名不区分大小写），避免依赖 appcmd 过滤参数的版本差异。
        /// </summary>
        /// <param name="listCommand">appcmd list 命令（list apppool / list site）。</param>
        /// <param name="objectKind">对象类型说明（错误消息用）。</param>
        /// <param name="name">对象名。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>true 表示清单中存在该名称的对象。</returns>
        private static bool InventoryContainsObject(string listCommand, string objectKind, string name, Action<string> log)
        {
            var result = RunAppCmd(listCommand, log);
            EnsureAppCmdSucceeded(result, listCommand + "（查找 " + objectKind + " " + name + "）");
            return FindQuotedLine(result, name) != null;
        }

        /// <summary>在 appcmd 清单输出中查找指定名称对象的行：名称取行内首对双引号，忽略大小写。</summary>
        /// <param name="result">appcmd 执行结果。</param>
        /// <param name="name">对象名。</param>
        /// <returns>命中行原文；未命中返回 null。</returns>
        private static string FindQuotedLine(ProcessResult result, string name)
        {
            foreach (var line in result.StandardOutput)
            {
                var quoted = ExtractQuotedValue(line);
                if (string.Equals(quoted, name, StringComparison.OrdinalIgnoreCase))
                {
                    return line;
                }
            }

            return null;
        }

        /// <summary>判定 appcmd 输出行是否包含状态标记（如 state:Started）：按行子串忽略大小写比对。</summary>
        /// <param name="line">清单行原文。</param>
        /// <param name="marker">状态标记（如 state:Started）。</param>
        /// <returns>true 表示包含该标记。</returns>
        private static bool ContainsStateMarker(string line, string marker)
        {
            return line != null && line.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>提取一行 appcmd 输出中第一对双引号内的名称（如 SITE "X"、APPPOOL "X"、VDIR "站点/"）。</summary>
        /// <param name="line">清单行原文。</param>
        /// <returns>引号内名称；行内无成对引号返回 null。</returns>
        internal static string ExtractQuotedValue(string line)
        {
            if (line == null)
            {
                return null;
            }

            var openIndex = line.IndexOf('"');
            if (openIndex < 0)
            {
                return null;
            }

            var closeIndex = line.IndexOf('"', openIndex + 1);
            if (closeIndex < 0)
            {
                return null;
            }

            return line.Substring(openIndex + 1, closeIndex - openIndex - 1);
        }

        /// <summary>提取 appcmd 摘要括号内指定属性值（marker 之后到下一个右括号或行尾），如 physicalPath:。</summary>
        /// <param name="line">清单行原文。</param>
        /// <param name="marker">属性标记（含冒号，如 physicalPath:）。</param>
        /// <returns>属性值文本；行内无该标记返回 null。</returns>
        internal static string ExtractNamedValue(string line, string marker)
        {
            if (line == null)
            {
                return null;
            }

            var startIndex = line.IndexOf(marker, StringComparison.Ordinal);
            if (startIndex < 0)
            {
                return null;
            }

            startIndex += marker.Length;
            var endIndex = line.IndexOf(')', startIndex);
            if (endIndex < 0)
            {
                endIndex = line.Length;
            }

            return line.Substring(startIndex, endIndex - startIndex).Trim();
        }

        /// <summary>
        /// 判断一条 appcmd 站点清单行是否落在指定端口上：按 ":端口:" 子串比对，兼容 IPv4/IPv6 与
        /// 带主机名形态，与部署链环境检测的子串比对口径一致。
        /// </summary>
        /// <param name="siteLine">站点清单行原文。</param>
        /// <param name="port">目标端口。</param>
        /// <returns>true 表示该行监听目标端口。</returns>
        private static bool IsBindingOnPort(string siteLine, int port)
        {
            if (string.IsNullOrEmpty(siteLine))
            {
                return false;
            }

            return siteLine.Contains(":" + port.ToString() + ":");
        }
    }
}
