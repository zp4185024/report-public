// <copyright file="DatabaseConfigFileSync.cs" company="hd-report-center">
// 后端 Database.json 同步通道：部署时把表单数据库参数写进部署包内后端 Configuration\Database.json，
// 与环境变量通道（机器级 + 应用池级）互为兜底——2026-11-18 用户拍板：数据库配置必须随部署更新到
// 程序自己的数据配置文件，否则两条环境变量通道同时失效（老 WAS 快照读不到机器级变量、appcmd
// 拒写应用池级变量）时后端回退包内开发占位连接串，接口无响应（2026-11-17/11-18 连续现场教训）。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.IO;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>
    /// 后端数据配置文件同步：只做行内值替换（DbType 与 ConnectionString 两个键），保留原文件全部
    /// 注释与排版——文件头部的 Oracle/MySQL 连接串示例注释对现场排障仍有价值，且文件本身是
    /// Furion 启动必读配置，结构破坏等于把站点改挂。连接串含密码，日志与异常侧一律不得回显。
    /// </summary>
    public static class DatabaseConfigFileSync
    {
        /// <summary>
        /// DbType 行匹配：仅命中非注释行内首个字符串值；负向先行排除以 // 开头的示例注释行，
        /// 避免把文件头部的 Oracle/MySQL 示例注释一并改写。suffix 组保留行尾逗号与行内注释。
        /// </summary>
        private static readonly Regex DbTypeLineRegex = new Regex(
            @"^(?!\s*//)(?<prefix>\s*""DbType""\s*:\s*"")[^""]*(?<suffix>""[^\r\n]*)",
            RegexOptions.Multiline | RegexOptions.Compiled);

        /// <summary>
        /// ConnectionString 行匹配：与 DbType 行同构——只替换双引号包裹的值本身，保留行尾逗号与
        /// 行内注释；连接串值按三库格式恒不含双引号，[^"]* 即完整值域。
        /// </summary>
        private static readonly Regex ConnectionStringLineRegex = new Regex(
            @"^(?!\s*//)(?<prefix>\s*""ConnectionString""\s*:\s*"")[^""]*(?<suffix>""[^\r\n]*)",
            RegexOptions.Multiline | RegexOptions.Compiled);

        /// <summary>
        /// 把运行时数据库参数同步进部署包内后端 Configuration\Database.json：有表单密码时按表单参数
        /// 构建 DbType + 连接串双写；密码缺失但机器级连接串变量已有值时仅同步连接串（DbType 保持文件
        /// 原值，兼容跳过初始化且不重填密码的更新部署）；两者皆无则降级提示不改动文件，让既有部署语义
        /// 不变。文件缺失或键行缺失视为部署包损坏，直接抛错阻断部署。
        /// </summary>
        /// <param name="options">部署参数（表单校验后的数据库段与包路径）。</param>
        /// <param name="log">部署日志回调。</param>
        /// <param name="machineConnectionStringReader">
        /// 机器级连接串读取委托（缺省读真实机器级环境变量）；仅为冒烟测试可测性而暴露，生产调用恒省略。
        /// </param>
        public static void SyncRuntimeDatabaseJson(
            DeploymentOptions options, Action<string> log, Func<string> machineConnectionStringReader = null)
        {
            // 阶段一：解析同步来源。优先表单密码实时构建（DbType + 连接串一起换）；次选机器级既有
            // 连接串（只换连接串）；都没有则不动文件——与 MachineEnvironment 的降级语义保持一致。
            var password = Environment.GetEnvironmentVariable(MachineEnvironment.PasswordVariable, EnvironmentVariableTarget.Process);
            string connectionString;
            string dbTypeValue;
            if (!string.IsNullOrWhiteSpace(password))
            {
                connectionString = DatabaseBootstrapper.BuildRuntimeConnectionString(options, password);
                dbTypeValue = options.DbType.ToString();
            }
            else
            {
                var reader = machineConnectionStringReader
                    ?? (() => Environment.GetEnvironmentVariable(MachineEnvironment.ConnectionStringVariable, EnvironmentVariableTarget.Machine));
                connectionString = reader();
                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    log("[提示] 未提供数据库密码且机器级连接串变量也无值，跳过后端 Database.json 同步："
                        + "后端将回退包内开发占位连接串，接口若连库失败请补填密码重跑部署。");
                    return;
                }

                dbTypeValue = null;
            }

            // 阶段二：定位目标文件并做编码保真读取。部署包内后端目录必然带 Configuration\Database.json
            // （打包闸门核对过）；缺失即包损坏，不能静默跳过，否则本通道形同虚设。
            var targetPath = Path.Combine(options.BackendPhysicalPath, "Configuration", "Database.json");
            if (!File.Exists(targetPath))
            {
                throw new InvalidOperationException(
                    "部署包内缺少后端数据库配置文件 " + targetPath
                    + "，无法同步数据库连接配置；请核对部署包完整性（backend\\Configuration\\Database.json 必须随包分发）。");
            }

            var rawBytes = File.ReadAllBytes(targetPath);
            var hadBom = rawBytes.Length >= 3
                && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
            var content = File.ReadAllText(targetPath);

            // 阶段三：行内值替换。DbType 仅在表单构建通道下替换（机器级兜底通道保持原值）；
            // 连接串恒替换；任一键未命中视为文件结构异常直接抛错，杜绝“半更新”状态静默落盘。
            var hasDbTypeKey = DbTypeLineRegex.IsMatch(content);
            if (dbTypeValue != null && !hasDbTypeKey)
            {
                throw new InvalidOperationException(
                    "Database.json 未找到可替换的 DbType 键行，文件结构异常，拒绝半更新：" + targetPath);
            }

            if (!ConnectionStringLineRegex.IsMatch(content))
            {
                throw new InvalidOperationException(
                    "Database.json 未找到可替换的 ConnectionString 键行，文件结构异常，拒绝半更新：" + targetPath);
            }

            var updated = dbTypeValue == null
                ? content
                : DbTypeLineRegex.Replace(content, m => m.Groups["prefix"].Value + dbTypeValue + m.Groups["suffix"].Value, 1);
            updated = ConnectionStringLineRegex.Replace(
                updated, m => m.Groups["prefix"].Value + connectionString + m.Groups["suffix"].Value, 1);

            // 阶段四：写回并落日志。编码保真（源文件无 BOM 则写回也无 BOM）；连接串含密码，
            // 日志只确认同步事实与 DbType，不回显任何连接串内容。
            File.WriteAllText(targetPath, updated, new UTF8Encoding(hadBom));
            WarnRootLevelOverride(options.BackendPhysicalPath, log);
            if (dbTypeValue != null)
            {
                log("==> 已把后端 Database.json 同步为表单数据库参数（DbType=" + dbTypeValue
                    + "，连接串含密码不回显；环境变量通道失效时后端按此文件连库兜底）。");
            }
            else
            {
                log("==> 已把机器级既有连接串同步进后端 Database.json（DbType 保持文件原值，连接串不回显）。");
            }
        }

        /// <summary>
        /// 检查后端站点根目录是否残留手放的 Database.json：Furion 配置扫描目录含空串时根目录会被
        /// 二次扫描且同名文件后添加者恒赢（2026-11-18 ilspycmd 反编译定案），根目录残留份会压过本次
        /// 同步的 Configuration 份造成“改了配置却没生效”。只警告不删——现场文件不允许部署器静默删除，
        /// 提示现场按“单一真源”处置后重跑即可。
        /// </summary>
        /// <param name="backendPhysicalPath">后端站点物理路径。</param>
        /// <param name="log">部署日志回调。</param>
        private static void WarnRootLevelOverride(string backendPhysicalPath, Action<string> log)
        {
            var rootLevelCopy = Path.Combine(backendPhysicalPath, "Database.json");
            if (!File.Exists(rootLevelCopy))
            {
                return;
            }

            log("[警告] 后端站点根目录存在手放的 Database.json（" + rootLevelCopy
                + "），Furion 配置扫描会让它压过刚同步的 Configuration\\Database.json；"
                + "请删除该根目录残留份保持单一真源后回收应用池，否则数据库配置可能不生效。");
        }
    }
}
