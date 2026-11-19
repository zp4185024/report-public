// <copyright file="HlyyConfigGenerator.cs" company="hd-report-center">
// 合理用药运行配置生成器：平移自 HD.RationalDrug.Setup 的 EnsureConfigs/WriteRendered/BuildDatabaseTemplate/
// WriteDatabaseJson——appsettings + Configuration 全套模板渲染（JWT 密钥按次随机生成），Database.json 落
// 维护窗口态，初始化成功后切生产态。2026-11-19 用户拍板改为覆盖式：目标已存在不再拒绝，先自动备份原文件
// （*.bak-时间戳）再写新值——消灭"重跑/拷包残留必失败"的摩擦，备份保留人工回退通道。net48 化：Database.json
// 用固定模板串生成（结构与 B 侧序列化产物语义一致），JWT 随机数与十六进制编码改用框架 API。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.IO;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>
    /// 合理用药配置生成：模板缺失抛错、目标已存在抛 IOException（含上次失败安装残留时的处置指引）、
    /// 占位符 Ordinal 替换、残留 __TOKEN__ 抛错、UTF-8 无 BOM 落盘——全部与 B 侧已验证语义一致。
    /// </summary>
    public static class HlyyConfigGenerator
    {
        /// <summary>模板残留占位符检测（与 B 侧/NginxMounter 同款口径）。</summary>
        private static readonly Regex ResidualTokenPattern = new Regex("__[A-Z_]+__", RegexOptions.Compiled);

        /// <summary>
        /// 生成全套运行配置：backend/appsettings.json 与 backend/Configuration 各文件；
        /// ImageSharp 要求 webroot 存在，发行包为纯 API 不带 wwwroot，生成前补建空目录。
        /// </summary>
        /// <param name="options">部署参数（包根与后端物理路径取产品档案布局）。</param>
        /// <param name="dbTypeText">数据库方言文本（SqlServer/MySql/Oracle，写入 Database.json DbType）。</param>
        /// <param name="connectionString">完整连接串（含密码，绝不回显）。</param>
        /// <param name="maintenanceState">true=落维护窗口态（即将执行初始化）；false=直接落生产态
        /// （勾选"跳过数据库初始化"=用户声明库已就绪，2026-11-19 目标机实机教训：跳过初始化而留维护态，
        /// Production 门禁拒启后端，登录配置接口 502）。</param>
        /// <param name="log">部署日志回调。</param>
        public static void Generate(DeploymentOptions options, string dbTypeText, string connectionString, bool maintenanceState, Action<string> log)
        {
            var deployment = Path.Combine(options.PackageRoot, "deployment");
            var backendRoot = options.BackendPhysicalPath;
            var configRoot = Path.Combine(backendRoot, "Configuration");
            Directory.CreateDirectory(configRoot);

            // ImageSharp(Web.Core AddImageSharp)要求webroot存在；发行包为纯API不带wwwroot，安装时补建空目录。
            var webRoot = Path.Combine(backendRoot, "wwwroot");
            if (!Directory.Exists(webRoot))
            {
                Directory.CreateDirectory(webRoot);
                log("已补建backend/wwwroot空目录（ImageSharp中间件要求）。");
            }

            WriteRendered(Path.Combine(deployment, "appsettings.template.json"), Path.Combine(backendRoot, "appsettings.json"), null, log);
            WriteRendered(Path.Combine(deployment, "App.template.json"), Path.Combine(configRoot, "App.json"), new[] { new Replacement("__BACKEND_PORT__", options.BackendPort.ToString()) }, log);
            var jwtKey = BuildRandomHexKey();
            WriteRendered(Path.Combine(deployment, "JWT.template.json"), Path.Combine(configRoot, "JWT.json"), new[] { new Replacement("__JWT_SIGNING_KEY__", jwtKey) }, log);
            log("JWT签名密钥已按次生成（64位十六进制，日志不回显）。");
            WriteRendered(Path.Combine(deployment, "Cache.template.json"), Path.Combine(configRoot, "Cache.json"), null, log);
            WriteRendered(Path.Combine(deployment, "Captcha.template.json"), Path.Combine(configRoot, "Captcha.json"), null, log);
            WriteRendered(Path.Combine(deployment, "Logging.template.json"), Path.Combine(configRoot, "Logging.json"), null, log);

            // Startup对Upload(OSSProvider)/EventBus/OAuth/DeepSeek等段为强制读取，缺失即启动失败；一并生成完整最小配置集。
            WriteRendered(Path.Combine(deployment, "Upload.template.json"), Path.Combine(configRoot, "Upload.json"), null, log);
            WriteRendered(Path.Combine(deployment, "EventBus.template.json"), Path.Combine(configRoot, "EventBus.json"), null, log);
            WriteRendered(Path.Combine(deployment, "OAuth.template.json"), Path.Combine(configRoot, "OAuth.json"), null, log);
            WriteRendered(Path.Combine(deployment, "DeepSeek.template.json"), Path.Combine(configRoot, "DeepSeek.json"), null, log);

            if (File.Exists(Path.Combine(configRoot, "Database.json")))
            {
                BackupExistingFile(Path.Combine(configRoot, "Database.json"), log);
            }

            WriteDatabaseJson(backendRoot, dbTypeText, connectionString, maintenanceState, log);
            if (!maintenanceState)
            {
                log("勾选了跳过数据库初始化：Database.json 直接落生产态（三开关关闭），Production 门禁可正常放行。");
            }
        }

        /// <summary>写出Database.json（维护/生产两态）。目标已存在时由调用方先备份后覆写；
        /// 初始化后的生产态切换是对安装器自产文件的覆写，属同一安装事务的合法推进。</summary>
        /// <param name="backendRoot">后端产物根目录。</param>
        /// <param name="dbTypeText">数据库方言文本。</param>
        /// <param name="connectionString">完整连接串（含密码，绝不回显）。</param>
        /// <param name="maintenance">true=维护窗口态（建库/建表/种子开启）；false=生产态（全关）。</param>
        /// <param name="log">部署日志回调。</param>
        public static void WriteDatabaseJson(string backendRoot, string dbTypeText, string connectionString, bool maintenance, Action<string> log)
        {
            var target = Path.Combine(backendRoot, "Configuration", "Database.json");
            File.WriteAllText(target, BuildDatabaseJsonText(dbTypeText, connectionString, maintenance), new UTF8Encoding(false));
            log(maintenance ? "已写backend/Configuration/Database.json（维护窗口：建库/建表/种子开启）。" : "已切backend/Configuration/Database.json为生产态（全部初始化开关关闭）。");
        }

        /// <summary>覆盖前备份已存在的目标配置：原名 + .bak-yyyyMMddHHmmss 后缀副本，保留人工回退通道；
        /// 备份失败（占用/权限）不阻断部署主流程，仅落日志提示。连接串含密码的文件备份件同样不回显内容。</summary>
        /// <param name="targetPath">将被覆盖的目标文件完整路径。</param>
        /// <param name="log">部署日志回调。</param>
        private static void BackupExistingFile(string targetPath, Action<string> log)
        {
            try
            {
                var backupPath = targetPath + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
                File.Copy(targetPath, backupPath, true);
                log("目标配置已存在，将覆盖：已备份原文件为 " + Path.GetFileName(backupPath) + "。");
            }
            catch (Exception ex)
            {
                log("[提示] 目标配置已存在，覆盖前备份失败（" + ex.GetType().Name + "），继续直接覆盖。");
            }
        }

        /// <summary>构建 Database.json 全文：结构与 HD.RationalDrug.Setup.BuildDatabaseTemplate 的序列化产物
        /// 语义一致（ConfigId 1300000000001、下划线命名、连接串加密关闭、维护开关按窗口态取值）。</summary>
        /// <param name="dbTypeText">数据库方言文本。</param>
        /// <param name="connectionString">完整连接串。</param>
        /// <param name="maintenance">维护窗口态。</param>
        /// <returns>JSON 文本（UTF-8 无 BOM 落盘）。</returns>
        private static string BuildDatabaseJsonText(string dbTypeText, string connectionString, bool maintenance)
        {
            var dbFlag = maintenance ? "true" : "false";
            var lines = new[]
            {
                "{",
                "  \"DbConnection\": {",
                "    \"EnableConsoleSql\": false,",
                "    \"ConnectionConfigs\": [",
                "      {",
                "        \"ConfigId\": \"1300000000001\",",
                "        \"DbType\": \"" + EscapeJson(dbTypeText) + "\",",
                "        \"DbNickName\": \"合理用药独立库\",",
                "        \"ConnectionString\": \"" + EscapeJson(connectionString) + "\",",
                "        \"DbSettings\": {",
                "          \"EnableInitDb\": " + dbFlag + ",",
                "          \"EnableInitView\": false,",
                "          \"EnableDiffLog\": false,",
                "          \"EnableUnderLine\": true,",
                "          \"EnableConnStringEncrypt\": false",
                "        },",
                "        \"TableSettings\": {",
                "          \"EnableInitTable\": " + dbFlag + ",",
                "          \"EnableIncreTable\": false",
                "        },",
                "        \"SeedSettings\": {",
                "          \"EnableInitSeed\": " + dbFlag + ",",
                "          \"EnableIncreSeed\": false",
                "        }",
                "      }",
                "    ]",
                "  }",
                "}"
            };
            return string.Join(Environment.NewLine, lines);
        }

        /// <summary>模板渲染写出（覆盖式）：目标已存在时先备份原文件再写新值（2026-11-19 用户拍板，
        /// 消灭重跑/拷包残留必失败的摩擦）；占位符残留即失败。UTF-8 无 BOM 落盘。</summary>
        /// <param name="templatePath">随包模板完整路径。</param>
        /// <param name="targetPath">目标配置完整路径。</param>
        /// <param name="replacements">占位符替换清单；null 表示无替换。</param>
        /// <param name="log">部署日志回调。</param>
        private static void WriteRendered(string templatePath, string targetPath, Replacement[] replacements, Action<string> log)
        {
            if (!File.Exists(templatePath))
            {
                throw new InvalidOperationException("缺少随包模板：" + Path.GetFileName(templatePath));
            }

            if (File.Exists(targetPath))
            {
                BackupExistingFile(targetPath, log);
            }

            var text = File.ReadAllText(templatePath, Encoding.UTF8);
            if (replacements != null)
            {
                foreach (var replacement in replacements)
                {
                    // string.Replace(string,string) 恒为 Ordinal 比较，与 B 侧 Ordinal 语义一致。
                    text = text.Replace(replacement.Token, replacement.Value);
                }
            }

            if (ResidualTokenPattern.IsMatch(text))
            {
                throw new InvalidOperationException("模板渲染后仍残留占位符：" + Path.GetFileName(templatePath));
            }

            File.WriteAllText(targetPath, text, new UTF8Encoding(false));
            log("已生成 " + Path.GetFileName(targetPath) + "。");
        }

        /// <summary>生成 32 字节随机 JWT 签名密钥并转小写十六进制（64 位）。</summary>
        /// <returns>64 位十六进制密钥文本。</returns>
        private static string BuildRandomHexKey()
        {
            var keyBytes = new byte[32];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetBytes(keyBytes);
            }

            return BitConverter.ToString(keyBytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        /// <summary>JSON 字符串转义：反斜杠与双引号（连接串/方言文本值域内其余字符按 JSON 语义合法）。</summary>
        /// <param name="value">原始文本。</param>
        /// <returns>转义后的 JSON 字符串值文本。</returns>
        private static string EscapeJson(string value)
        {
            return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        /// <summary>模板占位符替换项：token 与替换值。</summary>
        private sealed class Replacement
        {
            /// <summary>占位符文本（形如 __BACKEND_PORT__）。</summary>
            public readonly string Token;

            /// <summary>替换值。</summary>
            public readonly string Value;

            /// <summary>构造替换项。</summary>
            /// <param name="token">占位符文本。</param>
            /// <param name="value">替换值。</param>
            public Replacement(string token, string value)
            {
                this.Token = token;
                this.Value = value;
            }
        }
    }
}
