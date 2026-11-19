// <copyright file="HlyyPackageChecker.cs" company="hd-report-center">
// 合理用药包完整性与基础数据自检：平移自 HD.RationalDrug.Setup 的 LoadPackageManifest/VerifyPackage——
// 必需文件存在性 + manifest 逐文件字节/SHA256 核对 + frontend/assets 齐备 + 目录冻结包与数据清单核对。
// net48 进程无 System.Text.Json，清单解析走框架内置 JavaScriptSerializer（零外部依赖）。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.IO;
    using System.IO.Compression;
    using System.Security.Cryptography;
    using System.Web.Script.Serialization;

    /// <summary>
    /// 合理用药包自检器：所有核对口径与 HD.RationalDrug.Setup.VerifyPackage 逐条一致——
    /// 16 项必需工件缺失即失败；manifest.files 内存在的条目做 bytes+sha256 逐文件核对；
    /// frontend/assets 非空；catalog/ 下恰好一个 catalog-frozen-*.zip 且内含清单声明的全部数据文件。
    /// </summary>
    public static class HlyyPackageChecker
    {
        /// <summary>必需工件相对路径（与打包脚本产物一一对应，正斜杠键与 manifest.json path 一致）。</summary>
        private static readonly string[] RequiredFiles =
        {
            "backend/Admin.NET.Web.Entry.exe", "backend/Admin.NET.Web.Entry.dll",
            "tools/catalog-import/HD.RationalDrug.CatalogImport.exe", "tools/catalog-import/HD.RationalDrug.CatalogImport.dll",
            "frontend/index.html", "deployment/App.template.json", "deployment/JWT.template.json", "deployment/Cache.template.json",
            "deployment/Captcha.template.json", "deployment/Logging.template.json", "deployment/Database.template.json",
            "deployment/appsettings.template.json", "deployment/Upload.template.json", "deployment/EventBus.template.json",
            "deployment/OAuth.template.json", "deployment/DeepSeek.template.json"
        };

        /// <summary>
        /// 执行包完整性与基础数据自检，返回问题清单（空=通过）；同时带出数据集名清单与批次备注。
        /// </summary>
        /// <param name="packageRoot">部署包根目录。</param>
        /// <param name="log">日志回调（自检过程说明；问题清单由调用方汇总输出）。</param>
        /// <param name="datasetNames">catalog/manifest.json 声明的数据集名清单。</param>
        /// <param name="batchNote">批次备注文本（形如“（批次20261112）”，无批次为空串）。</param>
        /// <returns>问题清单；空清单表示自检通过。</returns>
        public static List<string> VerifyPackage(string packageRoot, Action<string> log, out List<string> datasetNames, out string batchNote)
        {
            datasetNames = new List<string>();
            batchNote = string.Empty;
            var problems = new List<string>();

            // 阶段一：读包根 manifest.json（缺失降级为仅存在性检查，与 B 侧语义一致）。
            var manifest = LoadRootManifest(packageRoot);
            if (manifest == null)
            {
                problems.Add("包根manifest.json缺失或不完整；仅做存在性检查。");
            }

            var expectedFiles = new Dictionary<string, ExpectedEntry>(StringComparer.OrdinalIgnoreCase);
            if (manifest != null)
            {
                var fileArray = GetMember(manifest, "files") as IEnumerable;
                if (fileArray != null)
                {
                    foreach (var item in fileArray)
                    {
                        var dict = item as Dictionary<string, object>;
                        if (dict == null)
                        {
                            continue;
                        }

                        var path = AsString(GetMember(dict, "path"));
                        if (string.IsNullOrEmpty(path))
                        {
                            continue;
                        }

                        expectedFiles[path] = new ExpectedEntry
                        {
                            Bytes = AsLong(GetMember(dict, "bytes")),
                            Sha256 = AsString(GetMember(dict, "sha256")) ?? string.Empty
                        };
                    }
                }
            }

            // 阶段二：必需工件逐项核对——存在性 +（清单内存在时）字节与 SHA256。
            foreach (var relative in RequiredFiles)
            {
                var full = Path.Combine(packageRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full))
                {
                    problems.Add("缺少 " + relative);
                    continue;
                }

                ExpectedEntry expected;
                if (expectedFiles.TryGetValue(relative, out expected) && !ManifestEntryMatches(full, expected))
                {
                    problems.Add("摘要不一致 " + relative);
                }
            }

            // 阶段三：前端 assets 目录齐备（产物被压平/不完整时禁止安装）。
            var assetsDir = Path.Combine(packageRoot, "frontend", "assets");
            if (!Directory.Exists(assetsDir) || !HasAnyFile(assetsDir))
            {
                problems.Add("frontend/assets 缺失或为空（前端产物被压平/不完整）；禁止安装。");
            }

            // 阶段四：随包基础数据——catalog/ 下恰好一个冻结 zip，且 zip 内含清单声明的全部数据文件。
            var catalogDir = Path.Combine(packageRoot, "catalog");
            var zips = Directory.Exists(catalogDir) ? Directory.GetFiles(catalogDir, "catalog-frozen-*.zip") : new string[0];
            if (zips.Length != 1)
            {
                problems.Add("catalog/ 下应恰好有一个 catalog-frozen-*.zip 基础数据包。");
            }

            var manifestPath = Path.Combine(catalogDir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                problems.Add("catalog/manifest.json 缺失（基础数据清单）。");
                return problems;
            }

            try
            {
                var catalogManifest = ParseJsonObject(File.ReadAllBytes(manifestPath));
                if (catalogManifest == null)
                {
                    problems.Add("catalog/manifest.json 解析失败：结构不是 JSON 对象。");
                    return problems;
                }

                var batch = AsString(GetMember(catalogManifest, "batch"));
                var datasets = GetMember(catalogManifest, "datasets") as IEnumerable;
                if (datasets == null)
                {
                    problems.Add("catalog/manifest.json 缺少 datasets 数组。");
                    return problems;
                }

                foreach (var dataset in datasets)
                {
                    var dict = dataset as Dictionary<string, object>;
                    if (dict == null)
                    {
                        continue;
                    }

                    var name = AsString(GetMember(dict, "dataset")) ?? string.Empty;
                    datasetNames.Add(name);
                    var file = AsString(GetMember(dict, "file")) ?? string.Empty;
                    if (zips.Length == 1)
                    {
                        using (var archive = ZipFile.OpenRead(zips[0]))
                        {
                            if (archive.GetEntry("catalog/" + file) == null)
                            {
                                problems.Add("基础数据包缺少 " + file);
                            }
                        }
                    }
                }

                batchNote = string.IsNullOrWhiteSpace(batch) ? string.Empty : "（批次" + batch + "）";
            }
            catch (Exception ex)
            {
                problems.Add("catalog/manifest.json 解析失败：" + ex.GetType().Name);
            }

            return problems;
        }

        /// <summary>读取数据集名清单（安装器表单勾选用）：清单缺失或解析失败返回空清单，由调用方提示。</summary>
        /// <param name="packageRoot">部署包根目录。</param>
        /// <returns>数据集名清单（顺序与清单一致）。</returns>
        public static List<string> LoadDatasetNames(string packageRoot)
        {
            var names = new List<string>();
            var manifestPath = Path.Combine(packageRoot, "catalog", "manifest.json");
            if (!File.Exists(manifestPath))
            {
                return names;
            }

            try
            {
                var catalogManifest = ParseJsonObject(File.ReadAllBytes(manifestPath));
                var datasets = catalogManifest == null ? null : GetMember(catalogManifest, "datasets") as IEnumerable;
                if (datasets == null)
                {
                    return names;
                }

                foreach (var dataset in datasets)
                {
                    var dict = dataset as Dictionary<string, object>;
                    if (dict == null)
                    {
                        continue;
                    }

                    names.Add(AsString(GetMember(dict, "dataset")) ?? string.Empty);
                }
            }
            catch (Exception)
            {
                names.Clear();
            }

            return names;
        }

        /// <summary>读取包根 manifest.json 为字典；缺失或解析失败返回 null（由调用方降级处理）。</summary>
        /// <param name="packageRoot">部署包根目录。</param>
        /// <returns>根对象字典；不可得返回 null。</returns>
        private static Dictionary<string, object> LoadRootManifest(string packageRoot)
        {
            var path = Path.Combine(packageRoot, "manifest.json");
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                return ParseJsonObject(File.ReadAllBytes(path));
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>单文件摘要核对（清单内存在才核对）：字节数与 SHA256 双比对。</summary>
        /// <param name="full">文件完整路径。</param>
        /// <param name="expected">清单声明的字节与摘要。</param>
        /// <returns>true 表示一致。</returns>
        private static bool ManifestEntryMatches(string full, ExpectedEntry expected)
        {
            var info = new FileInfo(full);
            if (info.Length != expected.Bytes)
            {
                return false;
            }

            using (var stream = info.OpenRead())
            {
                using (var sha256 = SHA256.Create())
                {
                    var hash = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
                    return hash == expected.Sha256;
                }
            }
        }

        /// <summary>判断目录内是否至少有一个文件；目录不存在按空处理。</summary>
        /// <param name="directory">目标目录。</param>
        /// <returns>true 表示至少有一个文件。</returns>
        private static bool HasAnyFile(string directory)
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                return true;
            }

            return false;
        }

        /// <summary>把 JSON 字节解析为根对象字典（JavaScriptSerializer，net48 框架内置）。</summary>
        /// <param name="bytes">JSON 文本字节。</param>
        /// <returns>根对象字典；解析失败抛异常由调用方处置。</returns>
        private static Dictionary<string, object> ParseJsonObject(byte[] bytes)
        {
            var serializer = new JavaScriptSerializer();
            return serializer.Deserialize<Dictionary<string, object>>(System.Text.Encoding.UTF8.GetString(bytes));
        }

        /// <summary>从字典取成员；字典为 null 时返回 null。</summary>
        /// <param name="source">源字典。</param>
        /// <param name="name">成员名。</param>
        /// <returns>成员值；缺失返回 null。</returns>
        private static object GetMember(Dictionary<string, object> source, string name)
        {
            if (source == null)
            {
                return null;
            }

            object value;
            return source.TryGetValue(name, out value) ? value : null;
        }

        /// <summary>成员值转字符串（null 安全）。</summary>
        /// <param name="value">成员值。</param>
        /// <returns>字符串；null 返回 null。</returns>
        private static string AsString(object value)
        {
            return value as string;
        }

        /// <summary>成员值转长整型（JSON 数字在 JavaScriptSerializer 下可能为 int/long/decimal/double）。</summary>
        /// <param name="value">成员值。</param>
        /// <returns>长整型值；null 记 0。</returns>
        private static long AsLong(object value)
        {
            if (value == null)
            {
                return 0;
            }

            try
            {
                return Convert.ToInt64(value);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>manifest 单文件期望值：字节数与 SHA256。</summary>
        private sealed class ExpectedEntry
        {
            /// <summary>期望字节数。</summary>
            public long Bytes;

            /// <summary>期望 SHA256（小写 hex）。</summary>
            public string Sha256;
        }
    }
}
