// <copyright file="NginxMounter.cs" company="hd-report-center">
// nginx 挂载器：移植 start-deploy.ps1 的 nginx 环节——模板渲染、include 字节级插入、备份回滚、
// -t 校验、reload/启动与 TCP 探活；原配置只增不改，修改前自动备份，校验失败自动回滚。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net.Sockets;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>
    /// nginx 编排子系统：定位机器现有 nginx → 渲染 hd-report-center.conf（整文件覆盖，属部署脚本独占文件）
    /// → 主配置 http{} 追加 include（幂等 + 时间戳备份）→ nginx -t 验证（失败回滚）→ reload/启动 → 端口探活。
    /// </summary>
    public sealed class NginxMounter
    {
        /// <summary>
        /// 需要用户拍板时的确认回调（如接管非提权会话的 nginx 需结束全部实例）；null 表示无确认渠道，
        /// 相关环节按拒绝处理走失败路径。回调在部署线程调用，安装器侧负责弹窗并阻塞等待用户选择。
        /// </summary>
        public Func<string, bool> ConfirmAction { get; set; }

        /// <summary>部署脚本独占管理的 server 配置文件名（产品档案）：重复部署整文件覆盖安全。</summary>
        private static string ServerConfFileName
        {
            get { return ProductProfile.Current.NginxConfFileName; }
        }

        /// <summary>nginx 开机自启计划任务名：平台级共享命名（不挂任何单一产品名）。本机 nginx 是共享实例，
        /// 承载报表中心、合理用药等全部站点，自启任务归平台共用；后续其他产品部署器复用同一任务名，
        /// /F 覆盖注册保证全机只有一个任务在管这台 nginx。</summary>
        private const string AutostartTaskName = "his-med-nginx";

        /// <summary>模板渲染残留占位符检测：模板新增 token 而代码漏配时立即失败，防坏配置上线。</summary>
        private static readonly Regex ResidualTokenPattern = new Regex("__[A-Z_]+__", RegexOptions.Compiled);

        /// <summary>http 块定位正则：与部署脚本 Add-NginxIncludeLine 的匹配语义一致（行首允许缩进）。</summary>
        private static readonly Regex HttpBlockPattern = new Regex("(?m)^[ \t]*http[ \t]*\\{", RegexOptions.Compiled);

        /// <summary>nginx 安装检测结果：根目录、可执行文件与主配置路径。</summary>
        public sealed class NginxInstall
        {
            /// <summary>nginx 安装根目录（含 nginx.exe 与 conf\nginx.conf）。</summary>
            public string Prefix;

            /// <summary>nginx.exe 完整路径。</summary>
            public string ExePath;

            /// <summary>主配置 nginx.conf 完整路径。</summary>
            public string MainConfig;
        }

        /// <summary>
        /// nginx 环境现状检测（警告级，只读）：定位安装根并核对上次部署三类痕迹（独立 conf、include 行、备份），
        /// 文案与安装器环境检测历史输出一致。
        /// </summary>
        /// <param name="prefixInput">表单填写的 nginx 安装根目录（可空）。</param>
        /// <param name="log">检测日志回调。</param>
        /// <returns>本次检测累计的警告数量。</returns>
        public int DetectEnvironmentStatus(string prefixInput, Action<string> log)
        {
            // 阶段一：定位 nginx 安装根，表单填写优先、否则自动检测；检测不到只提示不算失败。
            var prefix = (prefixInput ?? string.Empty).Trim();
            var prefixSource = "（表单指定）";
            if (prefix.Length == 0)
            {
                prefix = FindInstallDirectory();
                prefixSource = "（自动检测）";
            }

            if (string.IsNullOrEmpty(prefix) || !File.Exists(Path.Combine(prefix, "nginx.exe")))
            {
                log(CheckSymbols.Warning + " 未检测到 nginx 安装目录（PATH 与常见目录均未命中）；可点“检测/浏览”指定，或勾选“跳过 nginx”只部署 IIS 后端。");
                return 1;
            }

            log(CheckSymbols.Pass + " 检测到 nginx 安装目录" + prefixSource + "：" + prefix);

            // 阶段二：读取主配置并核对三类痕迹；主配置缺失或不可读时降级为警告，不做无损以外的任何操作。
            var mainConfig = Path.Combine(prefix, "conf", "nginx.conf");
            if (!File.Exists(mainConfig))
            {
                log(CheckSymbols.Warning + " nginx 目录缺少 conf\\nginx.conf 主配置，无法核对上次部署痕迹，请人工确认该目录可用。");
                return 1;
            }

            string mainConfigText;
            try
            {
                // 与部署脚本一致按 ISO-8859-1 读取（字节级无损），ASCII 关键字匹配不受中文编码影响。
                mainConfigText = File.ReadAllText(mainConfig, Encoding.GetEncoding(28591));
            }
            catch (IOException)
            {
                log(CheckSymbols.Warning + " 无法读取 nginx 主配置文件，跳过上次部署痕迹核对。");
                return 1;
            }
            catch (UnauthorizedAccessException)
            {
                log(CheckSymbols.Warning + " 无权限读取 nginx 主配置文件，跳过上次部署痕迹核对。");
                return 1;
            }

            // 阶段三：痕迹汇总；三类痕迹任一存在都说明这台机器部署过，逐条列出并说明覆盖式更新语义。
            var serverConfPath = Path.Combine(prefix, "conf", ServerConfFileName);
            var hasServerConf = File.Exists(serverConfPath);
            var hasIncludeLine = mainConfigText.Contains(ServerConfFileName);
            var backupFiles = ListConfBackups(mainConfig);
            if (!hasServerConf && !hasIncludeLine && backupFiles.Length == 0)
            {
                log(CheckSymbols.Pass + " nginx 侧未发现上次部署痕迹（无 " + ServerConfFileName + "、无 include、无备份）。");
                return 0;
            }

            log(CheckSymbols.Warning + " 检测到上次部署痕迹：重复部署为覆盖式更新，" + ServerConfFileName + " 整文件覆盖、include 幂等跳过、修改主配置前自动再备份。");
            if (hasServerConf)
            {
                log("  - 已存在 " + serverConfPath);
            }

            if (hasIncludeLine)
            {
                log("  - 主配置已含 " + ServerConfFileName + " 的 include 行（重复部署幂等跳过）。");
            }

            if (backupFiles.Length > 0)
            {
                log("  - 存在 " + backupFiles.Length + " 个历史备份（nginx.conf.bak-*），最近：" + backupFiles[backupFiles.Length - 1]);
            }

            return 1;
        }

        /// <summary>
        /// 挂载前端到机器现有 nginx：渲染 server 配置 → 追加 include（备份 + 幂等）→ -t 验证（失败回滚）
        /// → reload/启动 → 探活；干跑模式只打印计划。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>nginx 安装信息；干跑模式返回 null。</returns>
        public NginxInstall MountFrontend(DeploymentOptions options, Action<string> log)
        {
            // 干跑只打印计划：不定位修改、不渲染文件、不碰进程，与部署脚本 WhatIf 分支文案对齐。
            if (options.DryRun)
            {
                log("[干跑预览] 将检测 nginx 并写入 " + ServerConfFileName + "（监听 " + options.NginxListenPort + "，前端静态 + /api 反代到 127.0.0.1:" + options.BackendPort + "），在 http{} 追加 include 后 reload，并注册开机自启计划任务 " + AutostartTaskName + "。");
                return null;
            }

            // 阶段一：定位 nginx 安装（表单指定优先，其次自动检测）；前端根目录指向包内 frontend。
            log("==> 定位 nginx 安装");
            var nginx = ResolveInstall(options.NginxPrefix);
            var frontendRoot = options.FrontendPhysicalPath;

            // 阶段一·补：零动作短路——配置/进程/端口三零变化时只探活直接返回（共享 nginx 全站零打扰）。
            if (this.TryZeroActionMount(nginx, options, frontendRoot, log))
            {
                return nginx;
            }

            // 阶段二：渲染 server 块配置；该文件由部署脚本独占管理，重复部署整文件覆盖安全。
            var serverConfPath = RenderServerConf(options, nginx.MainConfig, frontendRoot, log);
            log(string.Empty);
            log("即将写入的 nginx 配置要点：");
            log("  server 配置文件：" + serverConfPath);
            log("  监听端口/域名   ：" + options.NginxListenPort + " / " + options.ServerName);
            log("  前端静态根目录  ：" + frontendRoot);
            log("  /api 反代目标   ：http://127.0.0.1:" + options.BackendPort);

            // 阶段三：主配置追加 include（自动备份 + 幂等）；备份文件名带时间戳，不覆盖历史备份。
            var backupPath = nginx.MainConfig + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var includeAdded = AddIncludeLine(nginx.MainConfig, backupPath, log);

            // 阶段四：nginx -t 语法验证；失败自动回滚主配置并终止，绝不带着坏配置 reload。
            // nginx -t 的具体报错（如 [emerg] unknown directive ... conf:行号）只存在于其两路输出中，
            // 必须原样落日志并拼进异常消息，否则现场只知道退出码 1，无法定位配置错在哪一行。
            var testResult = ProcessRunner.Run(nginx.ExePath, "-t", nginx.Prefix, log, 30000);
            if (!testResult.ExitCode.HasValue || testResult.ExitCode.Value != 0)
            {
                LogProcessOutput("nginx -t", testResult, log);
                if (includeAdded)
                {
                    RestoreMainConfig(nginx.MainConfig, backupPath, log);
                }

                throw new InvalidOperationException("nginx -t 校验失败（nginx 报错见上方日志与下方摘要），已回滚主配置：" + DescribeProcessError(testResult) + BuildTestFailureGuidance(testResult));
            }

            // 阶段五：reload 或启动。Windows 版信号广播到全部 nginx 实例，已由表单提示知悉。
            // reload 失败若是"信号事件拒绝访问"（运行中的 nginx 由非提权会话手工启动），按零中断
            // 优先的阶梯处置：①经计划任务以用户（非提权）完整性级别重发 reload，承载多站点的共享
            // nginx 零中断，探活判定成败；②降权不可行时弹窗确认，结束全部实例并由部署器以当前
            // 会话接管重启（约 1-3 秒全站中断，新配置已过 nginx -t 预验证）；其他失败原样抛错。
            var errorLogPath = Path.Combine(nginx.Prefix, "logs", "error.log");
            var wasRunning = IsNginxProcessRunning();
            var tookOverFromOthers = false;
            var needStart = !wasRunning;
            var beforeReloadPids = wasRunning ? CaptureNginxPids() : new HashSet<int>();
            if (wasRunning)
            {
                var reloadResult = ProcessRunner.Run(nginx.ExePath, "-s reload", nginx.Prefix, log, 30000);
                if (!reloadResult.ExitCode.HasValue || reloadResult.ExitCode.Value != 0)
                {
                    LogProcessOutput("nginx reload", reloadResult, log);
                    var recoveredByUserSession = false;
                    if (IsOpenEventAccessDenied(reloadResult))
                    {
                        // 降权 reload 是否生效不能只看端口（旧配置可能本来就在服务），以 worker 进程
                        // PID 换代为准：reload 成功时 master 保留、worker 全部换新，PID 集合必变化。
                        recoveredByUserSession = TryReloadViaUserSession(nginx, log)
                            && WaitForReloadToTakeEffect(beforeReloadPids)
                            && WaitForPortReady(options.NginxListenPort, errorLogPath, log);
                        if (recoveredByUserSession)
                        {
                            log("==> 已通过用户会话降权 reload 生效，本机全部站点零中断。");
                        }
                    }

                    if (!recoveredByUserSession
                        && (!IsOpenEventAccessDenied(reloadResult) || !RequestTakeOverNginx(nginx, log)))
                    {
                        throw new InvalidOperationException("nginx reload 失败（nginx 报错见上方日志），另请查看 logs\\error.log。" + BuildReloadFailureGuidance(reloadResult));
                    }

                    tookOverFromOthers = !recoveredByUserSession;
                    needStart = tookOverFromOthers;
                }
            }

            if (needStart)
            {
                StartNginx(nginx);
            }

            // 阶段六：探活确认端口可用；不通则抛错终止，避免摘要里报一个访问不了的地址。
            if (!WaitForPortReady(options.NginxListenPort, errorLogPath, log))
            {
                // 接管重启兜底：机器 nginx 同时承载其他站点，启动异常时立即摘除本报表中心的
                // include 并重启，让原有站点先恢复，再向用户报告。
                if (tookOverFromOthers && RemoveIncludeLine(nginx.MainConfig, log))
                {
                    log("==> 接管启动异常：已摘除 " + ProductProfile.Current.DeployKeyword + " include 并重启，优先恢复本机原有站点。");
                    StartNginx(nginx);
                    if (IsNginxProcessRunning())
                    {
                        throw new InvalidOperationException("nginx 接管重启后前端端口 " + options.NginxListenPort + " 不可达；已自动摘除 " + ProductProfile.Current.DeployKeyword + " include 并重启，本机原有站点已恢复（nginx 进程在运行）。请检查 logs\\error.log 与端口占用后重试。");
                    }

                    throw new InvalidOperationException("nginx 接管重启失败，且摘除 include 重启后进程仍未恢复——请手工查看 " + errorLogPath + "，必要时从 conf 目录的 nginx.conf.bak-* 备份恢复配置后启动 nginx（本机原有站点当前可能不可访问）。");
                }

                throw new InvalidOperationException("nginx 端口 " + options.NginxListenPort + " 启动后不可达，请确认端口未被占用（可在表单更换 nginx 前端端口）。");
            }

            log("==> nginx 就绪：http://127.0.0.1:" + options.NginxListenPort);

            // 阶段七：注册开机自启——nginx for Windows 不是服务程序，服务器重启后无任何机制拉起它，
            // 全部站点（含本机原有站点）都会失联；挂载成功即注册 SYSTEM 开机自启任务并按交付缺陷
            // 校验成败，避免摘要全绿但重启后前端失联的隐性缺失。
            RegisterBootAutostart(nginx, log);
            log("==> nginx 开机自启已就绪：服务器重启后由计划任务 " + AutostartTaskName + " 自动拉起。");
            return nginx;
        }

        /// <summary>
        /// 解析 nginx 安装信息：表单指定优先（校验 nginx.exe 与主配置齐备），其次自动检测；
        /// 无人值守语义下检测不到直接失败并给出与部署脚本一致的指引。
        /// </summary>
        /// <param name="prefixInput">表单填写的安装根目录，可空。</param>
        /// <returns>nginx 安装信息。</returns>
        public NginxInstall ResolveInstall(string prefixInput)
        {
            // 入口一：显式指定安装根，主配置按默认 conf\nginx.conf 推导并校验存在。
            var prefix = (prefixInput ?? string.Empty).Trim();
            if (prefix.Length > 0)
            {
                var explicitPrefix = Path.GetFullPath(prefix);
                var explicitMainConfig = Path.Combine(explicitPrefix, "conf", "nginx.conf");
                if (!IsValidInstallDirectory(explicitPrefix, explicitMainConfig))
                {
                    throw new InvalidOperationException("指定的 nginx 目录不完整（缺 nginx.exe 或 conf\\nginx.conf）：" + explicitPrefix);
                }

                return new NginxInstall
                {
                    Prefix = explicitPrefix,
                    ExePath = Path.Combine(explicitPrefix, "nginx.exe"),
                    MainConfig = explicitMainConfig
                };
            }

            // 入口二：自动检测（PATH 与常见安装目录）；检测不到按无人值守语义直接失败。
            var detected = FindInstallDirectory();
            if (detected == null)
            {
                throw new InvalidOperationException("未检测到 nginx 安装目录；请在表单“安装根目录”里显式指定（或勾选“跳过 nginx”）。");
            }

            var confirmedPrefix = Path.GetFullPath(detected);
            var confirmedMainConfig = Path.Combine(confirmedPrefix, "conf", "nginx.conf");
            if (!IsValidInstallDirectory(confirmedPrefix, confirmedMainConfig))
            {
                throw new InvalidOperationException("nginx 目录不完整（缺 nginx.exe 或 conf\\nginx.conf）：" + confirmedPrefix);
            }

            return new NginxInstall
            {
                Prefix = confirmedPrefix,
                ExePath = Path.Combine(confirmedPrefix, "nginx.exe"),
                MainConfig = confirmedMainConfig
            };
        }

        /// <summary>
        /// 扫描 PATH 与常见安装位置中的 nginx.exe，返回第一个命中的安装根目录；都没有时返回 null。
        /// </summary>
        /// <returns>nginx 安装根目录或 null。</returns>
        public static string FindInstallDirectory()
        {
            // 形态一：PATH 中直接可用的 nginx.exe；坏条目（非法路径字符）跳过不中断扫描。
            var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var directory in pathVariable.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(directory))
                {
                    continue;
                }

                try
                {
                    var expanded = Environment.ExpandEnvironmentVariables(directory.Trim());
                    if (File.Exists(Path.Combine(expanded, "nginx.exe")))
                    {
                        return expanded;
                    }
                }
                catch (ArgumentException)
                {
                    continue;
                }
                catch (IOException)
                {
                    continue;
                }
            }

            // 形态二：常见安装目录逐一探测——按本机全部固定盘符推导候选（各盘根的 nginx、his_med\nginx、
            // tools\nginx 与 nginx-* 版本目录），不再依赖写死单一盘符的候选清单；现场约定目录
            // （如 D:\his_med\nginx）与任意盘符下的历史安装都随之覆盖，探测失败只少候选不中断。
            var candidates = new List<string>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                {
                    continue;
                }

                var driveRoot = drive.Name;
                candidates.Add(Path.Combine(driveRoot, "nginx"));
                candidates.Add(Path.Combine(driveRoot, "his_med", "nginx"));
                candidates.Add(Path.Combine(driveRoot, "tools", "nginx"));
                try
                {
                    foreach (var versionedDirectory in Directory.GetDirectories(driveRoot, "nginx-*"))
                    {
                        candidates.Add(versionedDirectory);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nginx"));
            foreach (var candidate in candidates)
            {
                try
                {
                    if (File.Exists(Path.Combine(candidate, "nginx.exe")))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    continue;
                }
                catch (IOException)
                {
                    continue;
                }
            }

            return null;
        }

        /// <summary>校验候选目录是否为可用的 nginx 安装根：nginx.exe 与主配置文件都必须真实存在。</summary>
        /// <param name="directory">安装根目录。</param>
        /// <param name="mainConfig">主配置完整路径。</param>
        /// <returns>true 表示目录可用。</returns>
        private static bool IsValidInstallDirectory(string directory, string mainConfig)
        {
            return File.Exists(Path.Combine(directory, "nginx.exe")) && File.Exists(mainConfig);
        }

        /// <summary>
        /// 渲染报表中心 server 块到 nginx 主配置同目录：读取包内模板、注入占位符、校验无残留后落盘。
        /// 字节语义与 New-ReportCenterNginxConfig.ps1 完全一致：UTF-8 无 BOM + 模板内容 + 末尾 CRLF。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="mainConfigPath">主配置完整路径（输出目录取其所在目录）。</param>
        /// <param name="frontendRoot">前端静态根目录。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>server 配置文件完整路径。</returns>
        public static string RenderServerConf(DeploymentOptions options, string mainConfigPath, string frontendRoot, Action<string> log)
        {
            // 输出目录取主配置所在目录：nginx 的 include 相对路径基于主配置目录（conf_prefix），两者必须同目录。
            var confDirectory = Path.GetDirectoryName(mainConfigPath);
            var serverConfPath = Path.Combine(confDirectory, ServerConfFileName);
            var content = RenderServerConfContent(options, frontendRoot);

            // 落盘必须 UTF-8 无 BOM——nginx 配置解析不认 BOM，会把 BOM+首字符当成指令名报
            // unknown directive "?#"（2026-11-16 本机 nginx 1.30.6 实测复现，旧实现与 PS5.1
            // Set-Content -Encoding UTF8 的 BOM 行为保持了一致，两个链路现场必炸）；内容末尾追加 CRLF。
            File.WriteAllText(serverConfPath, content + "\r\n", new UTF8Encoding(false));
            log("==> nginx 配置已生成：" + serverConfPath);
            return serverConfPath;
        }

        /// <summary>
        /// 在内存中渲染 server 块配置（不落盘）：零动作判定用它逐字节比对现配置，与写盘版共用同一套
        /// token 注入逻辑保证口径一致；模板缺失或残留占位符立即抛错，语义与写盘版完全一致。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="frontendRoot">前端静态根目录。</param>
        /// <returns>渲染后的配置全文（不含末尾 CRLF）。</returns>
        private static string RenderServerConfContent(DeploymentOptions options, string frontendRoot)
        {
            // 阶段一：读取模板原文（路径取产品档案），缺模板属于包自带资源缺失，立即失败并给出路径。
            var templatePath = Path.Combine(options.PackageRoot, ProductProfile.Current.NginxConfTemplateRelativePath);
            if (!File.Exists(templatePath))
            {
                throw new FileNotFoundException("nginx 配置模板缺失：" + templatePath);
            }

            // 阶段二：逐一替换占位符；占位符互不重叠，替换顺序不影响结果；前端根目录统一转正斜杠。
            var content = File.ReadAllText(templatePath);
            var tokens = new[]
            {
                new[] { "__LISTEN_PORT__", options.NginxListenPort.ToString(CultureInfo.InvariantCulture) },
                new[] { "__SERVER_NAME__", options.ServerName },
                new[] { "__FRONTEND_ROOT__", frontendRoot.Replace('\\', '/') },
                new[] { "__API_PREFIX__", "/api" },
                new[] { "__BACKEND_HOST__", "127.0.0.1" },
                new[] { "__BACKEND_PORT__", options.BackendPort.ToString(CultureInfo.InvariantCulture) },
                new[] { "__CLIENT_MAX_BODY_SIZE__", "1g" },
                new[] { "__PROXY_TIMEOUT__", "300s" }
            };
            foreach (var token in tokens)
            {
                content = content.Replace(token[0], token[1]);
            }

            // 阶段三：校验无残留占位符，防止模板新增 token 而渲染端漏配造成带 __TOKEN__ 的坏配置上线。
            var residual = ResidualTokenPattern.Match(content);
            if (residual.Success)
            {
                throw new InvalidOperationException("模板渲染后仍残留未注入的占位符：" + residual.Value + "，请检查安装器与模板是否同步。");
            }

            return content;
        }

        /// <summary>
        /// 零动作挂载判定（覆盖更新场景的零中断诉求）：新渲染配置与现存 hd-report-center.conf 逐字节一致
        /// + 主配置已含 include + nginx 进程在运行 → 只做端口探活并返回 true，不写文件、不 -t、不 reload、
        /// 不弹接管（共享多站点 nginx 全站零打扰）；任一不满足或探活失败返回 false 走完整挂载流程。
        /// </summary>
        /// <param name="nginx">nginx 安装信息。</param>
        /// <param name="options">部署参数。</param>
        /// <param name="frontendRoot">前端静态根目录。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>true 表示零动作挂载完成（端口已探活），false 表示需走完整流程。</returns>
        private bool TryZeroActionMount(NginxInstall nginx, DeploymentOptions options, string frontendRoot, Action<string> log)
        {
            // 阶段一：内存渲染并与现存 server 配置逐字节比对（写盘版内容 = 渲染全文 + CRLF，同口径比对）。
            var rendered = RenderServerConfContent(options, frontendRoot);
            var expectedBytes = new UTF8Encoding(false).GetBytes(rendered + "\r\n");
            var existingPath = Path.Combine(Path.GetDirectoryName(nginx.MainConfig), ServerConfFileName);
            if (!File.Exists(existingPath))
            {
                return false;
            }

            var actualBytes = File.ReadAllBytes(existingPath);
            if (actualBytes.Length != expectedBytes.Length)
            {
                return false;
            }

            for (var index = 0; index < expectedBytes.Length; index++)
            {
                if (actualBytes[index] != expectedBytes[index])
                {
                    return false;
                }
            }

            // 阶段二：主配置必须已含 include（幂等标记），且 nginx 进程确实在运行。
            var mainConfigText = File.ReadAllText(nginx.MainConfig, Encoding.GetEncoding(28591));
            if (!mainConfigText.Contains(ServerConfFileName) || !IsNginxProcessRunning())
            {
                return false;
            }

            // 阶段三：探活通过才算真零动作；端口未就绪说明 nginx 假活或配置已坏，回退完整流程兜底。
            var errorLogPath = Path.Combine(nginx.Prefix, "logs", "error.log");
            if (!WaitForPortReady(options.NginxListenPort, errorLogPath, log))
            {
                log("[nginx] 配置与进程均为零变化但端口未就绪，转完整挂载流程处理。");
                return false;
            }

            log("==> nginx 配置与上次部署完全一致且服务在运行：本次零动作（仅探活），不 reload 不重启，共享站点全站零打扰。");
            return true;
        }

        /// <summary>
        /// 在主 nginx.conf 的 http{} 中追加 include 行：字节级插入保证原文件其余内容（含编码）零改动；
        /// 已存在时幂等跳过；插入前先按时间戳备份原文件。
        /// </summary>
        /// <param name="mainConfigPath">主配置完整路径。</param>
        /// <param name="backupPath">备份文件完整路径。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>true 表示本次插入了 include；false 表示已存在而幂等跳过。</returns>
        public static bool AddIncludeLine(string mainConfigPath, string backupPath, Action<string> log)
        {
            // 阶段一：以 ISO-8859-1 单字节解码读取（字节↔字符一一对应，无损），用于定位 http{ 块与幂等检测。
            var latin1 = Encoding.GetEncoding(28591);
            var bytes = File.ReadAllBytes(mainConfigPath);
            var text = latin1.GetString(bytes);

            // 幂等：已引用本配置的机器重复执行时直接跳过，不重复追加也不重复备份。
            if (text.Contains(ServerConfFileName))
            {
                log("==> 主配置已包含 " + ServerConfFileName + " 的 include，跳过修改。");
                return false;
            }

            // 阶段二：定位第一个 http { 块；找不到说明主配置结构异常，拒绝盲改并交人工处理。
            var httpBlock = HttpBlockPattern.Match(text);
            if (!httpBlock.Success)
            {
                throw new InvalidOperationException("主配置中未找到 http { 块，无法自动追加 include，请人工检查：" + mainConfigPath);
            }

            // 阶段三：备份原文件（带时间戳防覆盖历史备份），随后按原文件换行风格插入 ASCII 注释与 include 行。
            File.Copy(mainConfigPath, backupPath, true);
            var newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var insertText = newline +
                "    # " + ProductProfile.Current.DeployKeyword + ": managed by deploy script (frontend static + /api proxy)." + newline +
                "    # remove the include line below to uninstall the " + ProductProfile.Current.DeployKeyword + " frontend." + newline +
                "    include " + ServerConfFileName + ";";
            var insertBytes = latin1.GetBytes(insertText);
            var insertPosition = httpBlock.Index + httpBlock.Length;

            // 阶段四：字节级拼接写回（前段原字节 + 插入段 + 后段原字节），原文件除插入点外逐字节不变。
            var newBytes = new byte[bytes.Length + insertBytes.Length];
            Array.Copy(bytes, 0, newBytes, 0, insertPosition);
            Array.Copy(insertBytes, 0, newBytes, insertPosition, insertBytes.Length);
            Array.Copy(bytes, insertPosition, newBytes, insertPosition + insertBytes.Length, bytes.Length - insertPosition);
            File.WriteAllBytes(mainConfigPath, newBytes);

            log("==> 已在 http{} 中追加 include（原文件备份：" + backupPath + "）");
            return true;
        }

        /// <summary>把主配置恢复到备份版本：nginx -t 校验失败时自动回滚，保证机器原有配置分毫未损。</summary>
        /// <param name="mainConfigPath">主配置完整路径。</param>
        /// <param name="backupPath">备份文件完整路径。</param>
        /// <param name="log">部署日志回调。</param>
        private static void RestoreMainConfig(string mainConfigPath, string backupPath, Action<string> log)
        {
            File.Copy(backupPath, mainConfigPath, true);
            log("==> 已回滚主配置到备份：" + backupPath);
        }

        /// <summary>
        /// 把原生进程的两路输出原样写入部署日志：nginx -t / reload 这类"报错只在自己输出里"的命令
        /// 失败时，现场必须能看到具体报错行（如 [emerg] unknown directive ... 配置文件:行号）才能定位根因，
        /// 不能只留一个退出码。
        /// </summary>
        /// <param name="label">日志前缀标签，如 nginx -t。</param>
        /// <param name="result">进程执行结果。</param>
        /// <param name="log">部署日志回调。</param>
        private static void LogProcessOutput(string label, ProcessResult result, Action<string> log)
        {
            foreach (var line in result.StandardOutput.Concat(result.StandardError))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    log("[" + label + "] " + line);
                }
            }
        }

        /// <summary>
        /// 按 nginx -t 输出归类 bind 失败并给出定向处置指引：新解压 nginx 的原厂默认 server 块固定监听 80，
        /// 而部署目标机必装 IIS（80 被 http.sys 占用），bind 失败会让整份主配置测试失败——2026-11-17 现场
        /// B 机实锤。命中 bind 报错时提取端口并点名“注释/改端口默认 server 块”的修法与无 BOM 铁律；
        /// 非 bind 类失败返回空串，由 DescribeProcessError 的原话摘要承担诊断。
        /// </summary>
        /// <param name="result">nginx -t 执行结果。</param>
        /// <returns>处置指引文本（含前后空格便于拼接）；非 bind 失败返回空串。</returns>
        private static string BuildTestFailureGuidance(ProcessResult result)
        {
            foreach (var line in result.StandardOutput.Concat(result.StandardError))
            {
                if (line == null || line.IndexOf("bind()", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                // 报错形如 bind() to 0.0.0.0:80 failed (10013: ...)，兼容 IPv6 [::]:80 与 10048 形态。
                var portMatch = Regex.Match(line, @"(?::|\])\s*(\d{1,5})\s+failed");
                if (!portMatch.Success)
                {
                    portMatch = Regex.Match(line, @"0\.0\.0\.0:(\d{1,5})");
                }

                var port = portMatch.Success ? portMatch.Groups[1].Value : "80";
                return " 处置指引：bind 失败说明端口 " + port + " 被其他程序占用（netstat -ano -p tcp | findstr :"
                    + port + " 查归属；PID 4/System 即本机 IIS，属正常现象勿动它）。新解压的 nginx 主配置自带"
                    + "原厂默认 server 块（listen " + port + "），请用记事本打开 conf\\nginx.conf 把该默认 server 块"
                    + "改为其他端口或整块注释（改完直接保存，勿另存为带 BOM 的 UTF-8——nginx conf 必须无 BOM），"
                    + "先手工执行 nginx.exe -t 自验通过再重跑部署。";
            }

            return string.Empty;
        }

        /// <summary>
        /// 从进程两路输出中挑最有诊断价值的行拼进异常消息：优先含 emerg/warn/crit/error 的行，
        /// 没有再兜底取全部非空行；最多 3 行并截断到约 300 字符，保证状态栏可读，完整输出已在日志区。
        /// </summary>
        /// <param name="result">进程执行结果。</param>
        /// <returns>摘要文本；无任何输出时返回提示文案。</returns>
        private static string DescribeProcessError(ProcessResult result)
        {
            var lines = result.StandardOutput
                .Concat(result.StandardError)
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .ToList();
            if (lines.Count == 0)
            {
                return "进程无输出，详情请查看 nginx logs\\error.log。";
            }

            var preferred = lines
                .Where(line => line.IndexOf("[emerg]", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("[warn]", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("[crit]", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
            var picked = preferred.Count > 0 ? preferred : lines;
            var text = string.Join(" | ", picked.Take(3));
            if (text.Length > 300)
            {
                text = text.Substring(0, 300) + "…";
            }

            return text;
        }

        /// <summary>
        /// 判断 reload 失败是否为"信号事件拒绝访问"形态：OpenEvent + Access is denied 说明运行中的
        /// nginx 主进程由非提权会话启动（如手工双击 nginx.exe），其信号事件带禁止高完整性写入标签，
        /// 提权部署器无法向其发跨完整性级别的 reload 信号。
        /// </summary>
        /// <param name="result">reload 进程执行结果。</param>
        /// <returns>true 表示属于该形态。</returns>
        private static bool IsOpenEventAccessDenied(ProcessResult result)
        {
            var allText = string.Join("\n", result.StandardOutput.Concat(result.StandardError));
            return allText.IndexOf("OpenEvent", StringComparison.OrdinalIgnoreCase) >= 0
                && allText.IndexOf("Access is denied", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 经计划任务以用户（非提权）完整性级别重发 reload：提权部署进程无法打开非提权 nginx 主进程的
        /// 信号事件，而 schtasks 默认以受限（非提升）令牌在创建用户的交互会话运行，同级别进程可正常
        /// 发信号——对承载多站点的共享 nginx 这是零中断路径。Windows 版 nginx 的 prefix 从进程当前
        /// 工作目录解析（任务默认 CWD=System32 会找不到 conf），因此落一个 %~dp0 自定位的 ASCII 批处理
        /// 由任务执行；任务用 /SC ONCE 排期且用后即删；reload 成败无法从计划任务取退出码，由调用方
        /// 以 worker PID 换代与端口探活判定。
        /// </summary>
        /// <param name="nginx">nginx 安装信息。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>true 表示降权 reload 已发起（成败由探活判定）；false 表示不可行，转接管路径。</returns>
        private static bool TryReloadViaUserSession(NginxInstall nginx, Action<string> log)
        {
            var taskName = ProductProfile.Current.NginxReloadTaskName;
            try
            {
                // 定长 ASCII 批处理（%~dp0 = 批处理所在目录 = nginx 安装根），规避任务默认 CWD
                // 与路径中文编码两类坑；批处理保留在安装根，重复部署整文件覆盖。
                var batchPath = Path.Combine(nginx.Prefix, ProductProfile.Current.NginxReloadBatchFileName);
                var batch = "@echo off\r\ncd /d \"%~dp0\"\r\nnginx.exe -s reload\r\n";
                File.WriteAllText(batchPath, batch, new ASCIIEncoding());

                // /SC ONCE /ST 为 schtasks 必要排期参数（缺省报"缺少强制选项 'sc'"），任务即建即跑即删。
                log("[执行] schtasks 创建一次性降权任务重发 nginx -s reload");
                var create = ProcessRunner.Run("schtasks", "/Create /F /SC ONCE /ST 00:00 /TN \"" + taskName + "\" /TR \"" + batchPath + "\"", nginx.Prefix, log, 15000);
                var launched = create.ExitCode.HasValue && create.ExitCode.Value == 0;
                if (launched)
                {
                    var run = ProcessRunner.Run("schtasks", "/Run /TN \"" + taskName + "\"", nginx.Prefix, log, 15000);
                    launched = run.ExitCode.HasValue && run.ExitCode.Value == 0;
                }

                ProcessRunner.Run("schtasks", "/Delete /F /TN \"" + taskName + "\"", nginx.Prefix, log, 15000);
                if (!launched)
                {
                    log("[降权 reload] 计划任务创建或运行失败，转接管路径。");
                }

                return launched;
            }
            catch (Exception ex)
            {
                log("[降权 reload] 异常：" + ex.Message + "；转接管路径。");
                return false;
            }
        }

        /// <summary>
        /// 统计主配置内 server 站点块数量（用于接管弹窗提示共享 nginx 的影响面）；读取失败返回 0。
        /// </summary>
        /// <param name="mainConfigPath">主配置完整路径。</param>
        /// <returns>server 块数量。</returns>
        private static int CountServerBlocks(string mainConfigPath)
        {
            try
            {
                return Regex.Matches(File.ReadAllText(mainConfigPath, Encoding.GetEncoding(28591)), "(?m)^\\s*server\\s*\\{").Count;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// 从主配置摘除部署脚本插入的 hd-report-center 受管注释（两行：功能说明行与 remove the
        /// include line 提示行）与 include 行（接管重启兜底，优先恢复本机原有站点）；与主配置读写
        /// 同用 ISO-8859-1 字节语义，中文等非 ASCII 字节原样保留，未找到受管行时不改文件返回 false。
        /// </summary>
        /// <param name="mainConfigPath">主配置完整路径。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>true 表示已摘除并回写。</returns>
        private static bool RemoveIncludeLine(string mainConfigPath, Action<string> log)
        {
            try
            {
                // 摘除正则按产品档案关键字动态生成（受管注释行与 include 行都带产品关键字）。
                var keyword = Regex.Escape(ProductProfile.Current.DeployKeyword);
                var latin1 = Encoding.GetEncoding(28591);
                var text = File.ReadAllText(mainConfigPath, latin1);
                var stripped = Regex.Replace(text, @"(?m)^[ \t]*#[^\r\n]*" + keyword + @"[^\r\n]*\r?\n", string.Empty);
                stripped = Regex.Replace(stripped, @"(?m)^[ \t]*#[^\r\n]*remove the include line[^\r\n]*\r?\n", string.Empty);
                stripped = Regex.Replace(stripped, @"(?m)^[ \t]*include[^\r\n]*" + keyword + @"\.conf[^\r\n]*;[ \t]*\r?\n", string.Empty);
                if (stripped == text)
                {
                    return false;
                }

                File.WriteAllText(mainConfigPath, stripped, latin1);
                log("==> 已从主配置摘除 " + ProductProfile.Current.DeployKeyword + " include 行。");
                return true;
            }
            catch (Exception ex)
            {
                log("摘除 include 行失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 请求接管非提权会话的 nginx：经确认回调征得用户同意后 taskkill 结束全部实例并轮询等待进程
        /// 消亡（强杀退出有短暂延迟，避免新旧实例端口抢占），返回 true 表示已接管、调用方应以当前
        /// 会话重新启动 nginx；无确认渠道或用户拒绝时返回 false 维持失败路径。弹窗声明主配置内
        /// server 站点数量与约 1-3 秒的全站中断窗口，让用户对共享 nginx 的影响面知情。
        /// </summary>
        /// <param name="nginx">nginx 安装信息（taskkill 的工作目录取其安装根）。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>true 表示已完成结束动作可接管重启。</returns>
        private bool RequestTakeOverNginx(NginxInstall nginx, Action<string> log)
        {
            if (ConfirmAction == null)
            {
                return false;
            }

            var confirmed = false;
            try
            {
                var serverCount = CountServerBlocks(nginx.MainConfig);
                var sharedNote = serverCount > 0
                    ? "本机 nginx 主配置含 " + serverCount + " 个 server 站点配置，重启将带来约 1-3 秒的全站中断窗口，随后全部站点随配置恢复（新配置已通过 nginx -t 预验证）。"
                    : "重启将带来约数秒的中断窗口（新配置已通过 nginx -t 预验证）。";
                confirmed = ConfirmAction(
                    "运行中的 nginx 由非提权会话启动（如手工双击），部署器无法向其发送 reload 信号，降权 reload 也未生效。\n\n"
                    + sharedNote + "\n\n"
                    + "是否结束本机全部 nginx 进程并由部署器以当前会话重新启动？");
            }
            catch (Exception)
            {
                // 确认回调异常（如窗体已关闭）：按用户拒绝处理，走失败路径不接管。
                return false;
            }

            if (!confirmed)
            {
                log("==> 用户选择不接管 nginx，部署终止；可手工结束该 nginx 后重跑部署。");
                return false;
            }

            log("==> 已确认接管：结束全部 nginx 实例（taskkill /F /IM nginx.exe）。");
            ProcessRunner.Run("taskkill", "/F /IM nginx.exe", nginx.Prefix, log, 15000);
            for (var waitedMs = 0; IsNginxProcessRunning() && waitedMs < 5000; waitedMs += 300)
            {
                System.Threading.Thread.Sleep(300);
            }

            return true;
        }

        /// <summary>
        /// 判断 reload 失败是否为"信号事件拒绝访问"形态：OpenEvent + Access is denied 说明运行中的
        /// nginx 主进程由非提权会话启动（如手工双击 nginx.exe），其信号事件带禁止高完整性写入标签，
        /// 提权部署器无法向其发跨完整性级别的 reload 信号；返回现场处置指引（结束该 nginx 后重跑，
        /// 部署器将以当前会话重启并接管信号），其他失败形态返回空串不误导。
        /// </summary>
        /// <param name="result">reload 进程执行结果。</param>
        /// <returns>处置指引文本；非该形态为空串。</returns>
        private static string BuildReloadFailureGuidance(ProcessResult result)
        {
            if (!IsOpenEventAccessDenied(result))
            {
                return string.Empty;
            }

            return "该报错说明运行中的 nginx 主进程由非提权会话启动（如手工双击 nginx.exe），提权部署器无法向其发送 reload 信号；"
                + "可重跑部署并在弹窗中确认接管（部署器将结束全部 nginx 并以当前会话重启）；"
                + "或手工执行 taskkill /F /IM nginx.exe 后重跑部署。";
        }

        /// <summary>判断本机是否有 nginx 进程在运行：Windows 版 reload 信号会广播到所有实例，只做存在性判断。</summary>
        /// <returns>true 表示存在 nginx 进程。</returns>
        public static bool IsNginxProcessRunning()
        {
            return Process.GetProcessesByName("nginx").Length > 0;
        }

        /// <summary>抓取当前全部 nginx 进程 PID 集合：reload 前后对比判定重载是否真正生效——reload 成功时
        /// master 保留、worker 全部换新，PID 集合必变化；信号没送进去则集合纹丝不动。</summary>
        /// <returns>当前 nginx 进程 PID 集合。</returns>
        private static HashSet<int> CaptureNginxPids()
        {
            var pids = new HashSet<int>();
            foreach (var process in Process.GetProcessesByName("nginx"))
            {
                pids.Add(process.Id);
            }

            return pids;
        }

        /// <summary>轮询等待降权 reload 生效：出现旧集合之外的新 PID（worker 换代）即认为重载成功，
        /// 至多等待 10 秒；超时未变化说明信号仍未送进主进程，返回 false 转接管路径。</summary>
        /// <param name="beforePids">reload 前抓取的 nginx 进程 PID 集合。</param>
        /// <returns>true 表示检测到 PID 换代。</returns>
        private static bool WaitForReloadToTakeEffect(HashSet<int> beforePids)
        {
            for (var waitedMs = 0; waitedMs < 10000; waitedMs += 300)
            {
                System.Threading.Thread.Sleep(300);
                foreach (var process in Process.GetProcessesByName("nginx"))
                {
                    if (!beforePids.Contains(process.Id))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 启动 nginx 主进程：以安装根为工作目录、隐藏窗口启动；nginx 自行 fork worker，进程句柄随即释放。
        /// </summary>
        /// <param name="nginx">nginx 安装信息。</param>
        private static void StartNginx(NginxInstall nginx)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = nginx.ExePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = nginx.Prefix
            };
            using (var process = Process.Start(startInfo))
            {
                // 不等待退出：nginx master 常驻运行，句柄释放不会终止进程。
                if (process != null)
                {
                    process.Dispose();
                }
            }
        }

        /// <summary>
        /// 注册 nginx 开机自启计划任务（schtasks /SC ONSTART，SYSTEM 账户，开机即拉起 nginx）：
        /// nginx for Windows 不是服务程序、安装器也不改注册表服务，计划任务是零额外文件、
        /// 离线可用的自启方案；任务命令显式带 -p 安装根，不依赖工作目录，路径内引号兼容空格目录。
        /// 本机 nginx 是承载多产品站点的共享实例，任务用平台级共享名，后续其他产品部署器复用同一名
        /// /F 覆盖注册即可接手同一任务，不会各自另建；部署器自身重复部署同样幂等。
        /// 注册失败按交付缺陷抛错终止并附手工命令，避免“部署全绿但重启后 nginx（连同全部站点）失联”。
        /// </summary>
        /// <param name="nginx">nginx 安装信息（提供 exe 完整路径与安装根）。</param>
        /// <param name="log">部署日志回调。</param>
        private static void RegisterBootAutostart(NginxInstall nginx, Action<string> log)
        {
            // 阶段一：组装任务动作命令行——"nginx.exe" -p "安装根"。/TR 内层引号经 \" 转义后由
            // schtasks 原样存入任务，开机时任务计划按该命令行启动，含空格路径也不断参。
            var prefix = nginx.Prefix.TrimEnd('\\');
            var taskCommand = "\"\\\"" + nginx.ExePath + "\\\" -p \\\"" + prefix + "\\\"\"";
            var arguments = "/Create /F /SC ONSTART /RU SYSTEM /TN \"" + AutostartTaskName + "\" /TR " + taskCommand;
            log("[执行] 注册开机自启计划任务：" + AutostartTaskName + "（ONSTART / SYSTEM，平台共享命名；本机原有站点随 nginx 一并自启）");

            // 阶段二：执行注册并校验退出码；失败回显完整输出并把手工命令写进异常供现场补救。
            var createResult = ProcessRunner.Run("schtasks", arguments, nginx.Prefix, log, 15000);
            if (!createResult.ExitCode.HasValue || createResult.ExitCode.Value != 0)
            {
                LogProcessOutput("schtasks 注册自启任务", createResult, log);
                var manualCommand = "schtasks /Create /F /SC ONSTART /RU SYSTEM /TN \"" + AutostartTaskName + "\" /TR \"\\\"" + nginx.ExePath + "\\\" -p \\\"" + prefix + "\\\"\"";
                throw new InvalidOperationException("nginx 开机自启计划任务注册失败（退出码见上方日志），请以管理员身份手工执行：" + manualCommand);
            }

            // 阶段三：回读确认任务确实登记成功——schtasks 偶发静默失败时以查询退出码兜底把关。
            var queryResult = ProcessRunner.Run("schtasks", "/Query /TN \"" + AutostartTaskName + "\"", nginx.Prefix, log, 15000);
            if (!queryResult.ExitCode.HasValue || queryResult.ExitCode.Value != 0)
            {
                throw new InvalidOperationException("开机自启任务注册后查询失败（任务未登记生效），请检查任务计划程序后重试部署或手工注册任务 " + AutostartTaskName + "。");
            }
        }

        /// <summary>
        /// 轮询探测 nginx 端口是否已可建立 TCP 连接：启动/重载后握手失败重试（20 次 × 500ms），
        /// 全部失败时回读错误日志尾部辅助定位，与部署脚本 Test-NginxPortReady 一致。
        /// </summary>
        /// <param name="port">nginx 监听端口。</param>
        /// <param name="errorLogPath">nginx 错误日志完整路径。</param>
        /// <param name="log">部署日志回调。</param>
        /// <returns>true 表示端口已可连通。</returns>
        private static bool WaitForPortReady(int port, string errorLogPath, Action<string> log)
        {
            // 阶段一：轮询 TCP 握手，最多 20 次 × 500ms，覆盖 reload 热加载的常规耗时。
            for (var attempt = 1; attempt <= 20; attempt++)
            {
                using (var client = new TcpClient())
                {
                    try
                    {
                        var connectTask = client.ConnectAsync("127.0.0.1", port);
                        if (connectTask.Wait(1000) && client.Connected)
                        {
                            return true;
                        }
                    }
                    catch (SocketException)
                    {
                        // 端口尚未监听属于预期路径，继续下一轮重试。
                    }
                    catch (AggregateException)
                    {
                        // ConnectAsync 的连接拒绝异常经 Wait 以聚合异常抛出，同样按未就绪处理。
                    }
                }

                ProcessRunner.Sleep(500);
            }

            // 阶段二：端口始终不通时输出 nginx 错误日志尾部，让端口占用、配置错误等现场直接可见。
            DumpErrorLogTail(errorLogPath, log);
            return false;
        }

        /// <summary>输出 nginx 错误日志最后 20 行：探活失败时的现场快照，文件不存在时静默跳过。</summary>
        /// <param name="errorLogPath">错误日志完整路径。</param>
        /// <param name="log">部署日志回调。</param>
        private static void DumpErrorLogTail(string errorLogPath, Action<string> log)
        {
            // 只读尾部 20 行：与部署脚本 Get-Content -Tail 20 的取样口径一致。
            if (!File.Exists(errorLogPath))
            {
                return;
            }

            try
            {
                var allLines = File.ReadAllLines(errorLogPath);
                var tailStart = Math.Max(0, allLines.Length - 20);
                log("---- nginx error.log 尾部 ----");
                for (var index = tailStart; index < allLines.Length; index++)
                {
                    log(allLines[index]);
                }
            }
            catch (IOException)
            {
                // 日志被占用或读取失败不影响主流程，探活失败结论已由调用方抛出。
            }
        }

        /// <summary>列出主配置同目录下按时间戳命名的部署备份文件，读取失败时返回空数组降级处理。</summary>
        /// <param name="mainConfig">nginx.conf 完整路径。</param>
        /// <returns>备份文件完整路径数组（按文件名即时间戳升序）。</returns>
        private static string[] ListConfBackups(string mainConfig)
        {
            try
            {
                return Directory.GetFiles(Path.GetDirectoryName(mainConfig), "nginx.conf.bak-*");
            }
            catch (IOException)
            {
                return new string[0];
            }
            catch (UnauthorizedAccessException)
            {
                return new string[0];
            }
        }
    }
}
