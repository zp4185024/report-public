// <copyright file="DeploymentVerifier.cs" company="hd-report-center">
// 交付验证器：部署完成后对"后端接口 - 前端首页 - 前端静态资源"三环做真实 HTTP 探活，
// 以及打包阶段对前端 index.html 引用资源的齐备性核对；防止"摘要全绿但页面白屏"这类
// 配置性缺件漏网（2026-11-16 现场实测：前端 assets 目录缺文件、页面全 404 白屏）。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Net;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>
    /// 交付验证器：以真实 HTTP 请求验证部署产物可访问，验证结论写入部署日志并在失败时抛出
    /// 带缺失明细的异常终止部署（部署摘要不再只报"流程走完"，而要报"真的能访问"）。
    /// </summary>
    internal static class DeploymentVerifier
    {
        /// <summary>前端 index.html 内静态资源引用提取正则：覆盖 vite/rolldown 产物的 assets/ 下 js/css 引用。</summary>
        private static readonly Regex AssetReferencePattern = new Regex("assets/[A-Za-z0-9._\\-]+\\.(?:js|css)", RegexOptions.Compiled);

        /// <summary>
        /// 打包产物核对：前端 index.html 引用的 assets 文件必须在包内齐备，返回缺失清单（空=齐备）；
        /// index.html 本身缺失时返回只含 index.html 的清单，由调用方按缺失处理。
        /// </summary>
        /// <param name="frontendRoot">前端产物根目录（dist\report-center\frontend）。</param>
        /// <returns>缺失的相对路径清单。</returns>
        public static List<string> GetMissingFrontendAssets(string frontendRoot)
        {
            var missing = new List<string>();
            var indexPath = Path.Combine(frontendRoot, "index.html");
            if (!File.Exists(indexPath))
            {
                missing.Add("index.html");
                return missing;
            }

            foreach (var reference in ExtractAssetReferences(File.ReadAllText(indexPath)))
            {
                if (!File.Exists(Path.Combine(frontendRoot, reference.Replace('/', '\\'))))
                {
                    missing.Add(reference);
                }
            }

            return missing;
        }

        /// <summary>
        /// 交付验证①后端：直连 IIS 后端端口请求 /api/report-center/features。InProcess 托管首个请求
        /// 含 JIT 预热可能耗时数十秒，至多重试 maxWaitSeconds 秒；HTTP 200 视为接口可用，401/403 视为
        /// 服务已启动但该接口需鉴权（同样证明站点已拉起），404 视为接口缺失立即失败；5xx IIS 错误页
        /// （500.37 启动超时、500.30 启动崩溃、503 池停止等）立即失败不再傻等——失败前自动把后端
        /// stdout 日志尾部与 IIS 相关事件日志错误读进部署日志，现场不用再去翻日志。
        /// </summary>
        /// <param name="backendPort">后端 IIS 站点端口。</param>
        /// <param name="backendPhysicalPath">后端站点物理路径（stdout 日志在其 logs 子目录）。</param>
        /// <param name="log">部署日志回调。</param>
        /// <param name="maxWaitSeconds">等待后端就绪的最长秒数。</param>
        public static void VerifyBackend(int backendPort, string backendPhysicalPath, Action<string> log, int maxWaitSeconds = 60)
        {
            var probePath = ProductProfile.Current.BackendProbePath;
            var acceptsAnyResponse = ProductProfile.Current.BackendProbeAcceptsAnyResponse;
            var url = "http://127.0.0.1:" + backendPort + probePath;
            var deadline = DateTime.UtcNow.AddSeconds(maxWaitSeconds);
            while (true)
            {
                var probe = Probe(url, 15000);
                if (probe.StatusCode == 200)
                {
                    log(CheckSymbols.Pass + " 后端接口可用：" + url + "（HTTP 200，响应 " + probe.BodyLength + " 字节）");
                    return;
                }

                if (probe.StatusCode == 401 || probe.StatusCode == 403)
                {
                    log(CheckSymbols.Pass + " 后端已启动且接口在路由内（HTTP " + probe.StatusCode + "，该接口需鉴权），视同可用。");
                    return;
                }

                // 合理用药档案：后端根路径无稳定免鉴权端点，探针接受任意非 IIS 错误页响应——只要不是
                // IIS 错误页（500.30/500.37/503 等），即证明 ANCM 已把请求送进应用进程，站点已拉起。
                if (acceptsAnyResponse && probe.StatusCode >= 0 && ExtractIisErrorCode(probe.Body) == null)
                {
                    log(CheckSymbols.Pass + " 后端已启动：" + url + "（HTTP " + probe.StatusCode + "，非 IIS 错误页，视同可用）。");
                    return;
                }

                if (probe.StatusCode == 404)
                {
                    throw new InvalidOperationException("交付验证失败：后端已启动但 " + probePath + " 返回 404（接口缺失或路由前缀不符），请核对后端发布产物。");
                }

                // 5xx 且响应体是 IIS 错误页（含 HTTP Error 码）即定性失败：应用/池层面的问题等再久也不会好，
                // 立即收集 stdout 与事件日志后抛错；其余状态（无响应 -1、偶发 5xx 应用错误）按未就绪继续等待。
                var iisErrorCode = probe.StatusCode >= 500 ? ExtractIisErrorCode(probe.Body) : null;
                if (iisErrorCode != null)
                {
                    DumpBackendStartupDiagnostics(backendPhysicalPath, log);
                    DumpRecentIisEventErrors(log);
                    throw new InvalidOperationException(
                        "交付验证失败：后端返回 IIS 错误页 " + iisErrorCode + "（" + DescribeBackendIisErrorCode(iisErrorCode)
                        + "）。上方已自动收集后端 stdout 日志尾部与 IIS 相关事件日志；"
                        + "若 stdout 提示连接数据库超时/挂起，请核对应用池环境变量 " + MachineEnvironment.ConnectionStringVariable + " 的值"
                        + "（appcmd list apppool \"" + ProductProfile.Current.BackendSiteName + "\" /config），值含 \\, 形态即为转义被原样存储，"
                        + "移除该变量并执行 net stop was /y && net start w3svc 后重跑部署。");
                }

                if (DateTime.UtcNow >= deadline)
                {
                    DumpBackendStartupDiagnostics(backendPhysicalPath, log);
                    throw new InvalidOperationException(
                        "交付验证失败：后端接口 " + url + " 持续返回 HTTP " + (probe.StatusCode < 0 ? "无响应" : probe.StatusCode.ToString())
                        + "（应用池可能未启动或启动后崩溃）。上方已自动收集后端 stdout 日志（如有）；"
                        + "请再核对 IIS 应用池状态与 Windows 事件日志应用程序分类的 ANCM/IIS 条目。");
                }

                log("[交付验证] 后端返回 HTTP " + (probe.StatusCode < 0 ? "无响应" : probe.StatusCode.ToString()) + "，等待应用池拉起后重试...");
                System.Threading.Thread.Sleep(2000);
            }
        }

        /// <summary>提取 IIS 错误页中的错误码（如 500.37 / 500.30 / 502.5）：响应体含 "HTTP Error x.y" 形态
        /// 才认定是 IIS 错误页；应用自身 JSON/文本错误体返回 null 不误判。</summary>
        /// <param name="body">响应体文本。</param>
        /// <returns>错误码字符串（如 "500.37"）；非 IIS 错误页返回 null。</returns>
        internal static string ExtractIisErrorCode(string body)
        {
            if (string.IsNullOrEmpty(body))
            {
                return null;
            }

            var match = Regex.Match(body, @"HTTP Error (\d{3}(?:\.\d+)?)");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>按 IIS 错误码给出一句定性：500.37 启动超时（含数据库连接挂起这一现场实锤根因提示）、
        /// 500.30/500.3x 启动崩溃、500.19 配置错误、502.x 进程崩溃、503 池停止；未知码回落通用描述。</summary>
        /// <param name="code">IIS 错误码（如 500.37）。</param>
        /// <returns>定性文本。</returns>
        internal static string DescribeBackendIisErrorCode(string code)
        {
            if (string.IsNullOrEmpty(code))
            {
                return "未知错误";
            }

            if (code == "500.37")
            {
                return "ASP.NET Core 应用未在启动时限（120 秒）内完成启动，常见于应用启动阶段被数据库连接长期挂起";
            }

            if (code.StartsWith("500.3", StringComparison.Ordinal))
            {
                return "ASP.NET Core 应用启动失败（进程启动即退出，多为配置或依赖错误）";
            }

            if (code == "500.19")
            {
                return "web.config 配置错误";
            }

            if (code.StartsWith("502", StringComparison.Ordinal))
            {
                return "应用进程崩溃或未运行";
            }

            if (code == "503")
            {
                return "应用池停止或不可用";
            }

            if (code.StartsWith("500", StringComparison.Ordinal))
            {
                return "应用处理请求时出错";
            }

            return "IIS 侧错误";
        }

        /// <summary>
        /// 自动收集后端启动诊断（用户要求的"失败就让工具自己看日志"）：读取 backend\logs 下最新的
        /// stdout 日志文件尾部（最多 40 行）写进部署日志；stdout 未开启或无文件时明确提示，
        /// 绝不因读日志失败中断部署流程。
        /// </summary>
        /// <param name="backendPhysicalPath">后端站点物理路径。</param>
        /// <param name="log">部署日志回调。</param>
        public static void DumpBackendStartupDiagnostics(string backendPhysicalPath, Action<string> log)
        {
            // 阶段一：定位 logs 目录下最新 stdout 日志；目录缺失（未开 stdout 日志）按提示处理。
            string newestFile = null;
            try
            {
                var logsDirectory = Path.Combine(backendPhysicalPath, "logs");
                if (Directory.Exists(logsDirectory))
                {
                    foreach (var file in Directory.GetFiles(logsDirectory, "stdout*.log"))
                    {
                        if (newestFile == null || File.GetLastWriteTime(file) > File.GetLastWriteTime(newestFile))
                        {
                            newestFile = file;
                        }
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            if (newestFile == null)
            {
                log("[诊断] 未找到后端 stdout 日志（web.config stdoutLog 未开或应用未写日志）；"
                    + "可勾选“后端 stdout 日志”后重跑部署以获取启动细节。");
                return;
            }

            // 阶段二：读文件尾部（最多 64KB）取最后 40 行写进部署日志；读失败静默降级。
            log("[诊断] 后端 stdout 日志（最新：" + Path.GetFileName(newestFile) + "）尾部内容：");
            try
            {
                using (var stream = File.Open(newestFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var tailBytes = (int)Math.Min(64 * 1024, stream.Length);
                    stream.Seek(-tailBytes, SeekOrigin.End);
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        var lines = new List<string>();
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            lines.Add(line);
                        }

                        var startIndex = Math.Max(0, lines.Count - 40);
                        for (var index = startIndex; index < lines.Count; index++)
                        {
                            var content = lines[index].Length > 500 ? lines[index].Substring(0, 500) + "…" : lines[index];
                            log("[stdout] " + content);
                        }
                    }
                }
            }
            catch (IOException)
            {
                log("[诊断] stdout 日志读取失败（可能被 w3wp 占用），请稍后手工查看：" + newestFile);
            }
        }

        /// <summary>
        /// 查询 IIS 相关事件日志错误全文（尽力而为）：用 wevtutil 取应用程序日志中 ANCM/IIS/WAS 来源的
        /// 错误条目；查询失败（权限/系统差异）返回含手工指路的提示文本，绝不抛出。
        /// </summary>
        /// <param name="maxEntries">最多返回条目数。</param>
        /// <returns>事件日志文本（多行）。</returns>
        public static string QueryRecentIisEventErrors(int maxEntries)
        {
            var query = "qe Application /q:\"*[System[(Level=2) and (Provider[@Name='ANCM']"
                + " or Provider[@Name='IIS AspNetCore Module V2'] or Provider[@Name='WAS'])]]\""
                + " /c:" + maxEntries + " /rd:true /f:text";
            var result = ProcessRunner.Run("wevtutil.exe", query, null, null, 15000);
            if (!result.ExitCode.HasValue || result.ExitCode.Value != 0 || result.StandardOutput.Count == 0)
            {
                return "事件日志自动查询不可用，请手工查看：事件查看器 → Windows 日志 → 应用程序，"
                    + "筛选来源 ANCM / IIS AspNetCore Module V2 / WAS 的错误条目。";
            }

            return string.Join(Environment.NewLine, result.StandardOutput);
        }

        /// <summary>
        /// 自动收集 IIS 相关事件日志错误进部署日志（交付验证失败时的诊断通道）：逐行带 [事件] 前缀，
        /// 最多回显 60 行，超出注明"完整见事件查看器"。
        /// </summary>
        /// <param name="log">部署日志回调。</param>
        private static void DumpRecentIisEventErrors(Action<string> log)
        {
            log("[诊断] IIS 相关事件日志错误（最近最多 8 条）：");
            var emitted = 0;
            foreach (var line in QueryRecentIisEventErrors(8).Split('\n'))
            {
                var trimmed = line.TrimEnd('\r');
                if (emitted >= 60)
                {
                    log("[事件] …（其余内容略，完整见事件查看器）");
                    break;
                }

                log("[事件] " + trimmed);
                emitted++;
            }
        }

        /// <summary>
        /// 交付验证②前端：经 nginx 请求首页，要求 HTTP 200 且内容确实是入口页（含 assets 引用）；
        /// 随后对 index.html 引用的全部 assets 资源逐个请求并要求全部 200——这是 2026-11-16 现场
        /// "摘要全绿但页面白屏"（assets 目录缺文件全 404）事故的直接防线。
        /// </summary>
        /// <param name="nginxPort">nginx 前端监听端口。</param>
        /// <param name="log">部署日志回调。</param>
        public static void VerifyFrontendDelivery(int nginxPort, Action<string> log)
        {
            var baseUrl = "http://127.0.0.1:" + nginxPort;

            // 阶段一：首页探活——经 nginx 拉入口页，要求 200 且内容确含 assets 引用，排除错误页冒充入口页。
            var home = Probe(baseUrl + "/", 15000);
            if (home.StatusCode != 200)
            {
                throw new InvalidOperationException("交付验证失败：经 nginx 访问前端首页 " + baseUrl + "/ 返回 HTTP " + home.StatusCode + "（nginx 未服务该端口或前端根目录配置有误）。");
            }

            if (home.Body.IndexOf("assets/", StringComparison.OrdinalIgnoreCase) < 0)
            {
                throw new InvalidOperationException("交付验证失败：前端首页内容异常（未包含 assets 引用，疑似返回了错误页面而非入口页）。");
            }

            log(CheckSymbols.Pass + " 前端首页经 nginx 可访问（HTTP 200，响应 " + home.BodyLength + " 字节）。");

            // 阶段二：资源逐项探活——入口页引用的每个 assets 文件单独请求，404 即点名记入失败清单，
            // 全部通过才算交付（2026-11-16 现场 assets 全 404 白屏事故的直接防线）。
            var references = ExtractAssetReferences(home.Body);
            if (references.Count == 0)
            {
                throw new InvalidOperationException("交付验证失败：前端首页未引用任何 assets 资源，疑似前端产物不完整。");
            }

            var failures = new List<string>();
            foreach (var reference in references)
            {
                var asset = Probe(baseUrl + "/" + reference, 15000);
                if (asset.StatusCode == 200)
                {
                    log(CheckSymbols.Pass + " 前端资源 " + reference + " 可访问（" + asset.BodyLength + " 字节）。");
                }
                else
                {
                    failures.Add(reference + "（HTTP " + (asset.StatusCode < 0 ? "无响应" : asset.StatusCode.ToString()) + "）");
                    log(CheckSymbols.Blocking + " 前端资源缺失：" + reference + " 经 nginx 访问异常。");
                }
            }

            if (failures.Count > 0)
            {
                throw new InvalidOperationException("交付验证失败：前端静态资源经 nginx 访问异常——" + string.Join("；", failures) + "。请核对包内 " + ProductProfile.Current.FrontendRelativePath + " 的 assets 资源是否与 index.html 引用一致。");
            }

            log(CheckSymbols.Pass + " 前端静态资源 " + references.Count + " 项全部可访问。");
        }

        /// <summary>提取文本中的 assets 静态资源引用并去重排序：js/css 两类，覆盖 vite/rolldown 命名。</summary>
        /// <param name="html">入口页 HTML 文本。</param>
        /// <returns>去重排序后的相对引用清单（形如 assets/xxx.js）。</returns>
        private static List<string> ExtractAssetReferences(string html)
        {
            var references = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in AssetReferencePattern.Matches(html))
            {
                references.Add(match.Value);
            }

            return new List<string>(references);
        }

        /// <summary>发起一次 GET 探活：返回状态码与响应体（截断到 2MB）；无响应时状态码为 -1 不抛出。</summary>
        /// <param name="url">探活地址。</param>
        /// <param name="timeoutMs">超时毫秒数。</param>
        /// <returns>探活结果。</returns>
        private static ProbeResult Probe(string url, int timeoutMs)
        {
            var result = new ProbeResult { StatusCode = -1 };

            // 阶段一：发起 GET 并读取响应体（Proxy=null 避免系统代理劫持本机地址；截断 2MB 防异常大响应拖死验证）。
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "GET";
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                request.Proxy = null;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    result.StatusCode = (int)response.StatusCode;
                    using (var stream = response.GetResponseStream())
                    using (var memory = new MemoryStream())
                    {
                        var buffer = new byte[65536];
                        int read;
                        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            memory.Write(buffer, 0, read);
                            if (memory.Length > 2 * 1024 * 1024)
                            {
                                break; // 首页与接口响应远小于 2MB，防异常大响应拖死验证
                            }
                        }

                        result.BodyLength = (int)memory.Length;
                        result.Body = Encoding.UTF8.GetString(memory.ToArray());
                    }
                }
            }
            catch (WebException ex)
            {
                // 阶段二：异常兜底——WebException 带响应时取其状态码（404/5xx 等仍可用于判定），
                // 连接失败等无响应情况保持 -1，由调用方按未就绪处理。
                if (ex.Response is HttpWebResponse errorResponse)
                {
                    result.StatusCode = (int)errorResponse.StatusCode;
                }
            }

            return result;
        }

        /// <summary>探活结果：HTTP 状态码（无响应为 -1）、响应体长度与响应体文本（截断后）。</summary>
        private sealed class ProbeResult
        {
            /// <summary>HTTP 状态码；连接失败等无响应情况为 -1。</summary>
            public int StatusCode;

            /// <summary>响应体长度（字节）。</summary>
            public int BodyLength;

            /// <summary>响应体文本（UTF-8 解码，截断到 2MB）。</summary>
            public string Body = string.Empty;
        }
    }
}
