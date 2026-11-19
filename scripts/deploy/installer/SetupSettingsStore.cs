// <copyright file="SetupSettingsStore.cs" company="hd-report-center">
// 安装器配置记忆存储：把主窗体全部输入持久化到用户目录（%APPDATA%\hd-report-center-setup\settings.txt），
// 重开安装器静默回填；密码仅在“记住数据库密码”勾选时经 DPAPI（CurrentUser + 固定附加熵）加密后落盘。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Security.Cryptography;
    using System.Text;

    /// <summary>
    /// 主窗体一次输入的快照：字段与表单控件一一对应，只承载字符串与布尔值；
    /// 密码明文不进入快照，仅以 DPAPI 密文（base64）形态携带，保存与回填两个方向共用同一结构。
    /// </summary>
    public sealed class SetupSettingsSnapshot
    {
        /// <summary>数据库类型下拉文本（SqlServer/MySql/Oracle）。</summary>
        public string DbType;

        /// <summary>数据库服务器地址原文。</summary>
        public string DbServer;

        /// <summary>数据库端口原文（格式仍由部署前参数校验把关，存储层不重复校验）。</summary>
        public string DbPort;

        /// <summary>数据库名。</summary>
        public string DbName;

        /// <summary>数据库登录用户。</summary>
        public string DbUser;

        /// <summary>是否记住数据库密码（true 时密码经 DPAPI 加密存入 DbPasswordEncrypted）。</summary>
        public bool RememberDbPassword;

        /// <summary>数据库密码密文（DPAPI CurrentUser + 固定附加熵后的 base64；未勾选记住密码时为 null）。</summary>
        public string DbPasswordEncrypted;

        /// <summary>后端 IIS 端口原文。</summary>
        public string BackendPort;

        /// <summary>nginx 前端端口原文。</summary>
        public string NginxListenPort;

        /// <summary>server_name 原文（多域名空格分隔）。</summary>
        public string ServerName;

        /// <summary>nginx 安装根目录原文。</summary>
        public string NginxPrefix;

        /// <summary>部署目录原文（仅合理用药档案使用；空=与包目录同域包内运行）。</summary>
        public string DeployRoot;

        /// <summary>放行防火墙端口。</summary>
        public bool OpenFirewallPorts;

        /// <summary>持久化密码为机器级环境变量。</summary>
        public bool PersistDbEnvironment;

        /// <summary>跳过数据库初始化。</summary>
        public bool SkipDatabaseInit;

        /// <summary>跳过 nginx。</summary>
        public bool SkipNginx;

        /// <summary>后端 stdout 日志（排障）。</summary>
        public bool EnableStdoutLog;

        /// <summary>干跑预览（只读检查并打印计划）。</summary>
        public bool DryRun;
    }

    /// <summary>
    /// 配置记忆存储：负责 settings.txt 的读写与密码加解密。文件固定放用户目录而非部署包根——
    /// 现场重新解压新部署包时历史配置不随包丢失；任何读写失败都静默处理，配置记忆绝不妨碍部署主流程。
    /// </summary>
    public static class SetupSettingsStore
    {
        /// <summary>配置文件所在用户目录名（产品档案）。</summary>
        private static string SettingsFolderName
        {
            get { return ProductProfile.Current.SettingsFolderName; }
        }

        /// <summary>配置文件名。</summary>
        private const string SettingsFileName = "settings.txt";

        /// <summary>DPAPI 附加熵：固定常量串（含产品安装器标识），防止同机其他程序按默认熵直接解密密码密文。</summary>
        private static readonly byte[] PasswordEntropy = Encoding.UTF8.GetBytes(ProductProfile.Current.SettingsEntropy);

        /// <summary>获取配置文件完整路径：固定定位到当前登录用户 %APPDATA% 下的专属子目录。</summary>
        /// <returns>settings.txt 完整路径。</returns>
        public static string GetSettingsFilePath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                SettingsFolderName,
                SettingsFileName);
        }

        /// <summary>
        /// 静默保存快照：逐字段写成 key=编码值 行并整体覆写配置文件（UTF-8 无 BOM）；
        /// 空值字段跳过（加载端按默认值回落），目录不存在自动创建，任何 IO 失败吞掉不弹框。
        /// </summary>
        /// <param name="snapshot">表单输入快照；null 时直接忽略。</param>
        public static void Save(SetupSettingsSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            try
            {
                // 阶段一：把快照逐字段整理成 key=编码值 行清单；密码密文仅在勾选记住密码时携带，明文绝不落盘。
                var lines = new List<string>();
                AddSettingLine(lines, "DbType", snapshot.DbType);
                AddSettingLine(lines, "DbServer", snapshot.DbServer);
                AddSettingLine(lines, "DbPort", snapshot.DbPort);
                AddSettingLine(lines, "DbName", snapshot.DbName);
                AddSettingLine(lines, "DbUser", snapshot.DbUser);
                AddSettingLine(lines, "RememberDbPassword", snapshot.RememberDbPassword ? "true" : "false");
                AddSettingLine(lines, "DbPasswordEncrypted", snapshot.DbPasswordEncrypted);
                AddSettingLine(lines, "BackendPort", snapshot.BackendPort);
                AddSettingLine(lines, "NginxListenPort", snapshot.NginxListenPort);
                AddSettingLine(lines, "ServerName", snapshot.ServerName);
                AddSettingLine(lines, "NginxPrefix", snapshot.NginxPrefix);
                AddSettingLine(lines, "DeployRoot", snapshot.DeployRoot);
                AddSettingLine(lines, "OpenFirewallPorts", snapshot.OpenFirewallPorts ? "true" : "false");
                AddSettingLine(lines, "PersistDbEnvironment", snapshot.PersistDbEnvironment ? "true" : "false");
                AddSettingLine(lines, "SkipDatabaseInit", snapshot.SkipDatabaseInit ? "true" : "false");
                AddSettingLine(lines, "SkipNginx", snapshot.SkipNginx ? "true" : "false");
                AddSettingLine(lines, "EnableStdoutLog", snapshot.EnableStdoutLog ? "true" : "false");
                AddSettingLine(lines, "DryRun", snapshot.DryRun ? "true" : "false");

                // 阶段二：确保用户目录存在后整体覆写；配置记忆是体验增强，任何 IO 失败静默吞掉不影响部署。
                var filePath = GetSettingsFilePath();
                Directory.CreateDirectory(Path.GetDirectoryName(filePath));
                File.WriteAllText(filePath, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // 写盘失败（权限/磁盘/路径异常）不打扰现场，部署主流程不受影响。
            }
        }

        /// <summary>
        /// 静默读取配置快照：文件不存在或整体不可读返回 false（按首次使用处理）；文件可读时逐行解析，
        /// 坏行整行跳过、缺失字段保持默认值，绝不抛异常给调用方。
        /// </summary>
        /// <param name="snapshot">解析出的快照；仅在返回 true 时非 null。</param>
        /// <returns>true 表示配置文件存在且已解析（部分字段可能缺失）；false 表示无历史配置可用。</returns>
        public static bool TryLoad(out SetupSettingsSnapshot snapshot)
        {
            snapshot = null;

            // 阶段一：整体读取配置文件；文件不存在或不可读（首次使用/权限异常）按无历史配置静默返回。
            string content;
            try
            {
                content = File.ReadAllText(GetSettingsFilePath(), new UTF8Encoding(false));
            }
            catch (Exception)
            {
                return false;
            }

            // 阶段二：逐行拆 key=值 并反解码；坏行（无等号/编码损坏）整行跳过，缺失字段保持默认值回落。
            snapshot = new SetupSettingsSnapshot();
            foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                var separatorIndex = line.IndexOf('=');
                if (separatorIndex <= 0)
                {
                    continue;
                }

                var key = line.Substring(0, separatorIndex).Trim();
                string value;
                try
                {
                    value = Uri.UnescapeDataString(line.Substring(separatorIndex + 1));
                }
                catch (UriFormatException)
                {
                    continue;
                }

                ApplySetting(snapshot, key, value);
            }

            return true;
        }

        /// <summary>
        /// 把明文密码经 DPAPI（CurrentUser + 固定附加熵）加密为 base64 密文；
        /// 空密码返回 null 不加密，密文仅供当前 Windows 用户在本机解密。
        /// </summary>
        /// <param name="plainText">密码明文。</param>
        /// <returns>base64 密文；空密码返回 null。</returns>
        public static string EncryptPasswordToBase64(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
            {
                return null;
            }

            var cipherBytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plainText), PasswordEntropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(cipherBytes);
        }

        /// <summary>
        /// 解密 base64 密文回明文：换机器/换 Windows 用户/密文被改动等任何失败都返回 false（明文置 null），
        /// 调用方据此提示重新输入，绝不抛异常。
        /// </summary>
        /// <param name="encryptedBase64">保存时落盘的 base64 密文。</param>
        /// <param name="plainText">解密出的明文；失败时为 null。</param>
        /// <returns>true 表示解密成功。</returns>
        public static bool TryDecryptPasswordFromBase64(string encryptedBase64, out string plainText)
        {
            plainText = null;
            if (string.IsNullOrEmpty(encryptedBase64))
            {
                return false;
            }

            try
            {
                var plainBytes = ProtectedData.Unprotect(
                    Convert.FromBase64String(encryptedBase64), PasswordEntropy, DataProtectionScope.CurrentUser);
                plainText = Encoding.UTF8.GetString(plainBytes);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>追加一行 key=Uri 编码值：空值直接跳过，编码保证换行/等号/特殊字符不破坏行结构。</summary>
        /// <param name="lines">行清单容器。</param>
        /// <param name="key">存储键（固定 ASCII 字面量）。</param>
        /// <param name="value">原始值；null 或空串跳过。</param>
        private static void AddSettingLine(List<string> lines, string key, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            lines.Add(key + "=" + Uri.EscapeDataString(value));
        }

        /// <summary>按存储键把反解码后的值写入快照：未知键静默忽略，布尔键仅认小写 true。</summary>
        /// <param name="snapshot">待填充的快照。</param>
        /// <param name="key">存储键。</param>
        /// <param name="value">反解码后的原始值。</param>
        private static void ApplySetting(SetupSettingsSnapshot snapshot, string key, string value)
        {
            switch (key)
            {
                // 阶段一：文本类字段（数据库/端口/路径/域名）直接原样回填快照。
                case "DbType":
                    snapshot.DbType = value;
                    break;
                case "DbServer":
                    snapshot.DbServer = value;
                    break;
                case "DbPort":
                    snapshot.DbPort = value;
                    break;
                case "DbName":
                    snapshot.DbName = value;
                    break;
                case "DbUser":
                    snapshot.DbUser = value;
                    break;
                case "RememberDbPassword":
                    snapshot.RememberDbPassword = value == "true";
                    break;
                case "DbPasswordEncrypted":
                    snapshot.DbPasswordEncrypted = value;
                    break;
                case "BackendPort":
                    snapshot.BackendPort = value;
                    break;
                case "NginxListenPort":
                    snapshot.NginxListenPort = value;
                    break;
                case "ServerName":
                    snapshot.ServerName = value;
                    break;
                case "NginxPrefix":
                    snapshot.NginxPrefix = value;
                    break;
                case "DeployRoot":
                    snapshot.DeployRoot = value;
                    break;

                // 阶段二：勾选状态与密码密文（密码明文不落盘，仅密文键允许写入）。
                case "OpenFirewallPorts":
                    snapshot.OpenFirewallPorts = value == "true";
                    break;
                case "PersistDbEnvironment":
                    snapshot.PersistDbEnvironment = value == "true";
                    break;
                case "SkipDatabaseInit":
                    snapshot.SkipDatabaseInit = value == "true";
                    break;
                case "SkipNginx":
                    snapshot.SkipNginx = value == "true";
                    break;
                case "EnableStdoutLog":
                    snapshot.EnableStdoutLog = value == "true";
                    break;
                case "DryRun":
                    snapshot.DryRun = value == "true";
                    break;
            }
        }
    }
}
