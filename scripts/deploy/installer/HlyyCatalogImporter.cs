// <copyright file="HlyyCatalogImporter.cs" company="hd-report-center">
// 合理用药基础数据导入器：平移自 HD.RationalDrug.Setup 的 ImportCatalog/CheckCapacity/ParseExpressLimitMb
// 及其工具调用与输出解析原语——解包冻结目录 → 逐数据集 CatalogImport（进度逐行回显）→ 行数与来源摘要
// 对照清单三重核对 → 清理临时目录；导入前做 Express 整库容量预检（源字节×4.7 系数、90% 红线、三条出路）。
// net48 化：参数表用统一引号规则拼接（ArgumentList 为 .NET Core API），JSON 清单解析复用 HlyyPackageChecker。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.IO.Compression;
    using System.Text;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Web.Script.Serialization;

    /// <summary>
    /// 基础数据导入：写入的是目录准备区（kb 准备区语义），未发布临床知识——导入成功不等于知识已发布，
    /// 与 B 侧已验证语义一致；重复执行由工具侧 full 模式 + 失败回滚保证可重入。
    /// </summary>
    public static class HlyyCatalogImporter
    {
        /// <summary>Express 容量估算系数：源字节 → 库占用（含日志），按 drug_legacy 42.1万行≈4.0GB 实测推算。</summary>
        private const double SourceToDbFactor = 4.7;

        /// <summary>Express 红线系数：预计占用超过上限 90% 即拒绝导入。</summary>
        private const double ExpressLimitSafetyFactor = 0.9;

        /// <summary>解析目录导入工具完整路径：包内 tools\catalog-import 固定布局（产品档案提供相对路径）。</summary>
        /// <param name="options">部署参数。</param>
        /// <returns>工具 exe 完整路径。</returns>
        public static string ResolveToolPath(DeploymentOptions options)
        {
            if (string.IsNullOrEmpty(ProductProfile.Current.CatalogImportToolRelativePath))
            {
                throw new InvalidOperationException("当前产品档案未配置目录导入工具。");
            }

            return Path.Combine(options.PackageRoot, ProductProfile.Current.CatalogImportToolRelativePath);
        }

        /// <summary>取错误输出首行（避免多行堆栈入日志）。</summary>
        /// <param name="text">错误输出文本。</param>
        /// <returns>首行文本。</returns>
        public static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            var separatorIndex = text.IndexOf('\n');
            var line = separatorIndex < 0 ? text : text.Substring(0, separatorIndex);
            return line.Trim();
        }

        /// <summary>解析工具输出中的 key=value 计数（取最后一个匹配）。注意导入进度行形如 rows=123/470595
        /// （后跟斜杠），终局行形如 rows=470595;（后跟分号），用分号终结符区分。</summary>
        /// <param name="output">工具输出全文。</param>
        /// <param name="key">计数键名。</param>
        /// <returns>计数值。</returns>
        public static int ParseStatus(string output, string key)
        {
            var matches = Regex.Matches(output ?? string.Empty, "(?:^|[\\s;])" + key + "=(\\d+);");
            if (matches.Count == 0)
            {
                throw new InvalidOperationException("工具输出缺少 " + key + " 计数，无法核对。");
            }

            return int.Parse(matches[matches.Count - 1].Groups[1].Value, CultureInfo.InvariantCulture);
        }

        /// <summary>解析工具输出中的 key=文本 值（取最后一个匹配，值不含分号）。</summary>
        /// <param name="output">工具输出全文。</param>
        /// <param name="key">文本键名。</param>
        /// <returns>文本值；无匹配返回空串。</returns>
        public static string ParseText(string output, string key)
        {
            var matches = Regex.Matches(output ?? string.Empty, "(?:^|[\\s;])" + key + "=([^;\\r\\n]*)");
            return matches.Count == 0 ? string.Empty : matches[matches.Count - 1].Groups[1].Value.Trim();
        }

        /// <summary>同步运行外部工具并收集输出；onStdLine 逐行回调用于导入进度；timeoutMilliseconds 小于 0 表示不限时。</summary>
        /// <param name="fileName">工具完整路径。</param>
        /// <param name="arguments">参数数组（逐参数按 Windows 引号规则拼接）。</param>
        /// <param name="onStdLine">标准输出逐行回调，可为 null。</param>
        /// <param name="timeoutMilliseconds">超时毫秒数；负值表示不限时。</param>
        /// <returns>退出码、标准输出全文与标准错误全文。</returns>
        public static ToolRunResult RunTool(string fileName, string[] arguments, Action<string> onStdLine, int timeoutMilliseconds)
        {
            var start = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = JoinArguments(arguments),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            var process = Process.Start(start);
            if (process == null)
            {
                throw new InvalidOperationException("无法启动工具进程：" + Path.GetFileName(fileName));
            }

            var outputBuilder = new StringBuilder();
            var errorBuilder = new StringBuilder();
            process.OutputDataReceived += (sender, args) =>
            {
                if (args.Data == null)
                {
                    return;
                }

                lock (outputBuilder)
                {
                    outputBuilder.AppendLine(args.Data);
                }

                if (onStdLine != null)
                {
                    onStdLine(args.Data);
                }
            };
            process.ErrorDataReceived += (sender, args) =>
            {
                if (args.Data == null)
                {
                    return;
                }

                lock (errorBuilder)
                {
                    errorBuilder.AppendLine(args.Data);
                }
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // 等待退出；超时按进程树强杀并抛 TimeoutException（net48 走 taskkill /T）。
            if (timeoutMilliseconds < 0)
            {
                process.WaitForExit();
            }
            else if (!process.WaitForExit(timeoutMilliseconds))
            {
                try
                {
                    ProcessRunner.Run("taskkill", "/F /T /PID " + process.Id, null, null, 15000);
                }
                catch (Exception)
                {
                }

                process.WaitForExit(5000);
                throw new TimeoutException("工具执行超时，已终止。");
            }

            var result = new ToolRunResult
            {
                ExitCode = process.ExitCode,
                Output = outputBuilder.ToString(),
                Error = errorBuilder.ToString()
            };
            process.Dispose();
            return result;
        }

        /// <summary>把参数数组按 Windows 命令行引号规则拼成一个 Arguments 串：整体加引号、内部引号转义、
        /// 引号前反斜杠双写（net48 无 ArgumentList，连接串含空格/分号必须整参数传递）。</summary>
        /// <param name="arguments">参数数组。</param>
        /// <returns>拼接后的命令行参数串。</returns>
        private static string JoinArguments(string[] arguments)
        {
            var builder = new StringBuilder();
            foreach (var argument in arguments ?? new string[0])
            {
                if (builder.Length > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(QuoteArgument(argument));
            }

            return builder.ToString();
        }

        /// <summary>按 CommandLineToArgvW 语义把单个参数包引号：仅引号前的反斜杠双写，其余反斜杠原样。</summary>
        /// <param name="value">原始参数值。</param>
        /// <returns>带引号的参数文本。</returns>
        private static string QuoteArgument(string value)
        {
            var builder = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var character in value)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (character == '"')
                {
                    builder.Append('\\', (backslashes * 2) + 1);
                    builder.Append('"');
                    backslashes = 0;
                    continue;
                }

                builder.Append('\\', backslashes);
                backslashes = 0;
                builder.Append(character);
            }

            builder.Append('\\', backslashes * 2);
            builder.Append('"');
            return builder.ToString();
        }

        /// <summary>
        /// 基础数据导入主流程：容量预检 → 解包冻结 zip 到临时目录 → 逐数据集 CatalogImport →
        /// 终局行数与来源 sha256 双核对（不一致即抛错，回滚由工具侧负责）→ 清理临时目录。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="dbTypeText">数据库方言文本。</param>
        /// <param name="connectionString">完整连接串（含密码，绝不回显）。</param>
        /// <param name="datasets">勾选导入的数据集名清单。</param>
        /// <param name="log">部署日志回调。</param>
        public static void Import(DeploymentOptions options, string dbTypeText, string connectionString, List<string> datasets, Action<string> log)
        {
            var packageRoot = options.PackageRoot;
            CheckCapacity(options, dbTypeText, connectionString, datasets, log);

            // 阶段一：定位冻结 zip 与数据清单，建立 数据集名 →（行数, 摘要, 文件）对照表。
            var catalogDir = Path.Combine(packageRoot, "catalog");
            var zips = Directory.Exists(catalogDir) ? Directory.GetFiles(catalogDir, "catalog-frozen-*.zip") : new string[0];
            if (zips.Length != 1)
            {
                throw new InvalidOperationException("catalog/ 下应恰好有一个 catalog-frozen-*.zip 基础数据包。");
            }

            var zip = zips[0];
            var manifestPath = Path.Combine(catalogDir, "manifest.json");
            string batch;
            var expected = LoadCatalogManifest(manifestPath, out batch);

            // 阶段二：临时盘空间预检（解压总量 + 1GB 余量）。
            long totalBytes;
            using (var archive = ZipFile.OpenRead(zip))
            {
                totalBytes = 0;
                foreach (var entry in archive.Entries)
                {
                    totalBytes += entry.Length;
                }
            }

            var tempDrive = new DriveInfo(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar));
            if (tempDrive.AvailableFreeSpace < totalBytes + (1024L * 1024 * 1024))
            {
                throw new InvalidOperationException("临时目录所在盘剩余空间不足：解压需约" + (totalBytes / 1024 / 1024) + "MB+1GB余量。");
            }

            // 阶段三：解包 → 逐数据集导入 → 双核对。任一失败即抛错终止（已导入数据集不回滚，
            // 由工具侧 full 模式可重入语义保证重跑安全）。
            var tempRoot = Path.Combine(Path.GetTempPath(), "hlyy-catalog-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                log("解压基础数据包到临时目录（" + batch + "）…");
                // 临时目录为本进程新建的 GUID 目录，恒为空目录，两参解压即可（net48 无 overwrite 重载）。
                ZipFile.ExtractToDirectory(zip, tempRoot);
                var sourceRoot = tempRoot;
                foreach (var directory in Directory.EnumerateDirectories(tempRoot))
                {
                    sourceRoot = directory;
                    break;
                }

                var toolPath = ResolveToolPath(options);
                foreach (var name in datasets)
                {
                    if (!expected.ContainsKey(name))
                    {
                        throw new InvalidOperationException("数据清单中没有数据集：" + name);
                    }

                    var item = expected[name];
                    var file = Path.Combine(sourceRoot, item.File);
                    if (!File.Exists(file))
                    {
                        throw new InvalidOperationException("解压后缺少数据文件：" + item.File);
                    }

                    log("导入 " + name + "（清单行数" + item.Rows + "）…");
                    var run = RunTool(
                        toolPath,
                        new[]
                        {
                            "--dataset", name, "--file", file, "--source-system", "HIS-STANDARD-SNAPSHOT",
                            "--version", "HIS-snapshot-" + batch, "--mode", "full", "--dbtype", dbTypeText, "--conn", connectionString
                        },
                        line => log("  " + line),
                        -1);
                    if (run.ExitCode != 0)
                    {
                        throw new InvalidOperationException("数据集" + name + "导入失败：" + FirstLine(run.Error));
                    }

                    // 终局核对：rows 分号终结计数必须等于清单行数；sha256 必须等于清单来源摘要。
                    var rows = ParseStatus(run.Output, "rows");
                    var shaMatch = Regex.Match(run.Output, @"sha256=([0-9a-f]{64})");
                    var sha = shaMatch.Success ? shaMatch.Groups[1].Value : string.Empty;
                    if (rows != item.Rows)
                    {
                        throw new InvalidOperationException("数据集" + name + "导入行数" + rows + "与清单" + item.Rows + "不一致；导入已回滚标记失败。");
                    }

                    if (!string.Equals(sha, item.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("数据集" + name + "来源摘要与清单不一致；数据可能损坏，禁止继续。");
                    }

                    log("  " + name + " 完成：" + rows + "行核对一致，摘要一致。");
                }

                log("基础数据全部进入准备区（kb准备区语义，未发布临床知识）。");
            }
            finally
            {
                try
                {
                    Directory.Delete(tempRoot, true);
                    log("临时解压目录已清理。");
                }
                catch (Exception)
                {
                    log("临时解压目录清理失败，请手工删除：" + tempRoot);
                }
            }
        }

        /// <summary>读取 catalog/manifest.json 为 数据集名 →（行数, 摘要, 文件） 对照表。</summary>
        /// <param name="manifestPath">清单完整路径。</param>
        /// <param name="batch">批次名（无批次为空串）。</param>
        /// <returns>对照表。</returns>
        private static Dictionary<string, CatalogEntry> LoadCatalogManifest(string manifestPath, out string batch)
        {
            var expected = new Dictionary<string, CatalogEntry>(StringComparer.Ordinal);
            var serializer = new JavaScriptSerializer();
            var manifest = serializer.Deserialize<CatalogManifestDto>(Encoding.UTF8.GetString(File.ReadAllBytes(manifestPath)));
            batch = manifest == null ? string.Empty : (manifest.Batch ?? string.Empty);
            if (manifest == null || manifest.Datasets == null)
            {
                throw new InvalidOperationException("catalog/manifest.json 解析失败或缺少 datasets 数组。");
            }

            foreach (var dataset in manifest.Datasets)
            {
                if (string.IsNullOrEmpty(dataset.Dataset))
                {
                    continue;
                }

                expected[dataset.Dataset] = new CatalogEntry
                {
                    Rows = dataset.Rows,
                    Sha256 = dataset.Sha256 ?? string.Empty,
                    File = dataset.File ?? string.Empty
                };
            }

            return expected;
        }

        /// <summary>
        /// 导入前容量预检：SQL Server Express 整库（含日志）有硬上限（2008=4GB、2008R2起=10GB），超限会在
        /// 导入中途报文件组满；预计超限即拒绝并列出估算与三条出路，不在中途失败。非 SqlServer 或未勾选
        /// 数据集时跳过。
        /// </summary>
        /// <param name="options">部署参数。</param>
        /// <param name="dbTypeText">数据库方言文本。</param>
        /// <param name="connectionString">完整连接串。</param>
        /// <param name="datasets">勾选导入的数据集名清单。</param>
        /// <param name="log">部署日志回调。</param>
        private static void CheckCapacity(DeploymentOptions options, string dbTypeText, string connectionString, List<string> datasets, Action<string> log)
        {
            if (!string.Equals(dbTypeText, "SqlServer", StringComparison.OrdinalIgnoreCase) || datasets == null || datasets.Count == 0)
            {
                return;
            }

            var status = RunTool(
                ResolveToolPath(options),
                new[] { "status", "--dbtype", dbTypeText, "--conn", connectionString },
                null,
                2 * 60 * 1000);
            if (status.ExitCode != 0)
            {
                throw new InvalidOperationException("导入前状态查询失败：" + FirstLine(status.Error));
            }

            var edition = ParseText(status.Output, "edition");
            long currentMb;
            var currentText = ParseText(status.Output, "dbSizeMb");
            if (!long.TryParse(currentText, NumberStyles.Integer, CultureInfo.InvariantCulture, out currentMb))
            {
                currentMb = 0;
            }

            var limitMb = ParseExpressLimitMb(edition, status.Output);
            if (limitMb == null)
            {
                log("数据库版本" + edition + "（非Express，无整库上限）。");
                return;
            }

            // 按冻结 zip 内各数据集源字节汇总估算本次导入占用。
            var catalogDir = Path.Combine(options.PackageRoot, "catalog");
            var zips = Directory.Exists(catalogDir) ? Directory.GetFiles(catalogDir, "catalog-frozen-*.zip") : new string[0];
            if (zips.Length != 1)
            {
                throw new InvalidOperationException("catalog/ 下应恰好有一个 catalog-frozen-*.zip 基础数据包。");
            }

            var manifestPath = Path.Combine(catalogDir, "manifest.json");
            string batch;
            var expected = LoadCatalogManifest(manifestPath, out batch);
            var sourceBytes = new Dictionary<string, long>(StringComparer.Ordinal);
            using (var archive = ZipFile.OpenRead(zips[0]))
            {
                foreach (var pair in expected)
                {
                    var entry = archive.GetEntry("catalog/" + pair.Value.File);
                    if (entry != null)
                    {
                        sourceBytes[pair.Key] = entry.Length;
                    }
                }
            }

            long selectedSourceBytes = 0;
            foreach (var name in datasets)
            {
                long bytes;
                if (sourceBytes.TryGetValue(name, out bytes))
                {
                    selectedSourceBytes += bytes;
                }
            }

            var selectedMb = selectedSourceBytes / 1048576.0 * SourceToDbFactor;
            log("容量预检：版本=" + edition + "；整库上限=" + limitMb.Value + "MB；当前已用=" + currentMb + "MB；本次导入估算=" + selectedMb.ToString("F0", CultureInfo.InvariantCulture) + "MB（源字节×" + SourceToDbFactor + "）。");
            if (currentMb + selectedMb > limitMb.Value * ExpressLimitSafetyFactor)
            {
                throw new InvalidOperationException(
                    "目标库剩余空间不足以完成所选数据集导入（预计" + (currentMb + selectedMb).ToString("F0", CultureInfo.InvariantCulture) + "MB > 上限" + limitMb.Value + "MB×90%）。"
                    + "可选出路：①使用正式版SQL Server（无整库上限）；②在安装界面取消勾选大体积数据集（如material_legacy约2GB源文件）分库或分批导入；③先清理目标库。"
                    + "明细：所选=" + string.Join(",", datasets.ToArray()) + "。");
            }
        }

        /// <summary>Express 整库上限（MB）：2008(10.0.x)=4096，2008R2(10.50)及以后=10240；非 Express 返回 null。</summary>
        /// <param name="edition">版本文本（status 工具 edition=）。</param>
        /// <param name="statusOutput">status 工具输出全文（提取 productVersion）。</param>
        /// <returns>上限 MB；非 Express 为 null。</returns>
        private static long? ParseExpressLimitMb(string edition, string statusOutput)
        {
            if (edition.IndexOf("Express", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return null;
            }

            var version = Regex.Match(statusOutput ?? string.Empty, @"productVersion=([0-9]+(?:\.[0-9]+)*)");
            var majorNumber = 0.0;
            if (version.Success)
            {
                var parts = version.Groups[1].Value.Split('.');
                var majorText = parts[0];
                var minorText = parts.Length > 1 ? parts[1] : "0";
                double.TryParse(majorText + "." + minorText, NumberStyles.Float, CultureInfo.InvariantCulture, out majorNumber);
            }

            return majorNumber < 10.5 ? 4096L : 10240L;
        }

        /// <summary>目录导入工具运行结果：退出码与两路输出全文。</summary>
        public sealed class ToolRunResult
        {
            /// <summary>进程退出码。</summary>
            public int ExitCode;

            /// <summary>标准输出全文。</summary>
            public string Output = string.Empty;

            /// <summary>标准错误全文。</summary>
            public string Error = string.Empty;
        }

        /// <summary>数据清单单条目：数据集名、期望行数、来源 SHA256 与冻结包内文件名。</summary>
        private sealed class CatalogEntry
        {
            /// <summary>期望行数。</summary>
            public long Rows;

            /// <summary>来源 SHA256（小写 hex）。</summary>
            public string Sha256;

            /// <summary>冻结包内数据文件名。</summary>
            public string File;
        }

        /// <summary>catalog/manifest.json 根 DTO（JavaScriptSerializer 成员名不区分大小写匹配 JSON 键；属性形态避免 CS0649）。</summary>
        private sealed class CatalogManifestDto
        {
            /// <summary>批次名。</summary>
            public string Batch { get; set; }

            /// <summary>数据集条目数组。</summary>
            public CatalogDatasetDto[] Datasets { get; set; }
        }

        /// <summary>数据集条目 DTO。</summary>
        private sealed class CatalogDatasetDto
        {
            /// <summary>数据集名。</summary>
            public string Dataset { get; set; }

            /// <summary>期望行数。</summary>
            public long Rows { get; set; }

            /// <summary>来源 SHA256。</summary>
            public string Sha256 { get; set; }

            /// <summary>冻结包内数据文件名。</summary>
            public string File { get; set; }
        }
    }
}
