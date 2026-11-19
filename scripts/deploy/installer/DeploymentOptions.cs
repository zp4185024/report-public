// <copyright file="DeploymentOptions.cs" company="hd-report-center">
// 部署参数集合：安装器表单向编排器传递的全部输入，语义与 start-deploy.ps1 的参数一一对应。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.IO;

    /// <summary>
    /// 主库类型：与部署链脚本 -DbType 参数的三个合法取值一致。
    /// </summary>
    public enum ReportDatabaseType
    {
        /// <summary>SQL Server 主库：走建库 + T-SQL 结构升级脚本链路。</summary>
        SqlServer,

        /// <summary>Oracle 主库：走统一初始化脚本链路（DBA 建 schema 用户）。</summary>
        Oracle,

        /// <summary>MySQL 主库：走统一初始化脚本链路（建库并固定字符集）。</summary>
        MySql
    }

    /// <summary>
    /// 一次部署的全部参数：由安装器表单校验后组装，编排器与各子系统只读本对象，
    /// 不再回读界面控件，保证部署过程与表单状态解耦。产品差异（站点名/端口默认值/包布局）统一取自
    /// ProductProfile.Current，本类不再持有产品字面量。
    /// </summary>
    public sealed class DeploymentOptions
    {
        /// <summary>部署包根目录（exe 所在目录），包内 scripts 与 dist 均按此根推导。</summary>
        public string PackageRoot = string.Empty;

        /// <summary>后端 IIS 站点端口，nginx /api 反代目标端口与之保持一致。</summary>
        public int BackendPort = ProductProfile.Current.DefaultBackendPort;

        /// <summary>nginx 监听端口：用户浏览器访问的前端入口。</summary>
        public int NginxListenPort = ProductProfile.Current.DefaultNginxListenPort;

        /// <summary>nginx server_name，默认 '_' 占位；多域名用空格分隔。</summary>
        public string ServerName = "_";

        /// <summary>主库类型，初始化按类型分派建库或建 schema 用户。</summary>
        public ReportDatabaseType DbType = ReportDatabaseType.SqlServer;

        /// <summary>SqlServer/MySql 数据库地址。</summary>
        public string DbServer = string.Empty;

        /// <summary>SqlServer/MySql 数据库端口。</summary>
        public int DbPort = 1433;

        /// <summary>目标数据库名（MySql 为 schema 名）。</summary>
        public string DbName = string.Empty;

        /// <summary>数据库登录账号；密码只从环境变量 HD_REPORT_CENTER_DB_PASSWORD 读取。</summary>
        public string DbUser = string.Empty;

        /// <summary>Oracle 监听主机；DbType=Oracle 时必填。</summary>
        public string OracleHostName = string.Empty;

        /// <summary>Oracle 监听端口。</summary>
        public int OraclePort = 1521;

        /// <summary>Oracle 服务名；DbType=Oracle 时必填。</summary>
        public string ServiceName = string.Empty;

        /// <summary>Oracle DBA 管理账号（密码走产品档案指定的环境变量；合理用药档案不支持 Oracle）。</summary>
        public string OracleAdminUser = string.Empty;

        /// <summary>要新建的 Oracle schema 用户，默认与部署脚本一致为大写名。</summary>
        public string OracleNewUser = "HD_REPORT_CENTER";

        /// <summary>nginx 安装根目录（含 nginx.exe 与 conf\nginx.conf）；留空自动检测。</summary>
        public string NginxPrefix = string.Empty;

        /// <summary>跳过数据库初始化：仅在目标库已完成初始化且只更新应用时使用。</summary>
        public bool SkipDatabaseInit;

        /// <summary>跳过 nginx 环节：只部署 IIS 后端，不动前端反代。</summary>
        public bool SkipNginx;

        /// <summary>把当前进程的产品 DB 环境变量持久化为机器级变量。</summary>
        public bool PersistDbEnvironmentToMachine;

        /// <summary>在后端 web.config 打开 ANCM stdout 日志，仅排障时开启。</summary>
        public bool EnableStdoutLog;

        /// <summary>在 Windows 防火墙放行 nginx 端口与后端端口（入站 TCP）。</summary>
        public bool OpenFirewallPorts;

        /// <summary>跳过 .NET 运行时与 ANCM 预检；安装器不暴露该开关，恒为预检。</summary>
        public bool SkipRuntimeChecks;

        /// <summary>干跑预览：只输出计划与只读检查结果，不写入任何文件、不改 IIS/nginx/防火墙/数据库。</summary>
        public bool DryRun;

        /// <summary>本次勾选导入的基础数据集名清单（仅合理用药档案使用；null/空清单=跳过目录导入步骤）。</summary>
        public List<string> SelectedCatalogDatasets;

        /// <summary>
        /// 独立部署目录（仅合理用药档案表单提供；留空=与包目录同域包内运行）。填绝对路径时
        /// backend/frontend 先整目录落位到该目录（幂等），运行配置/IIS 站点/nginx root 全部指向
        /// 部署目录，包目录保持交付原态——语义与 v3 旧 Setup 的部署目录一致。
        /// </summary>
        public string DeployRoot = string.Empty;

        /// <summary>是否启用独立部署目录：DeployRoot 非空且与包根不同域时为 true（大小写不敏感比对）。</summary>
        public bool HasSeparateDeployRoot
        {
            get
            {
                var deployRoot = (DeployRoot ?? string.Empty).Trim();
                if (deployRoot.Length == 0)
                {
                    return false;
                }

                return !string.Equals(Path.GetFullPath(deployRoot).TrimEnd('\\'),
                    Path.GetFullPath(PackageRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>后端 IIS 站点/应用池名（取自产品档案）。</summary>
        public string BackendSiteName
        {
            get { return ProductProfile.Current.BackendSiteName; }
        }

        /// <summary>前端 IIS 站点/应用池名；本安装器恒由 nginx 托管前端，名字仅用于环境检测匹配。</summary>
        public string FrontendSiteName
        {
            get { return ProductProfile.Current.FrontendSiteName; }
        }

        /// <summary>
        /// 统一物理根目录：报表中心为包内 dist\report-center（与打包脚本产物结构一致）；
        /// 合理用药包根即前后端布局根（backend/frontend/tools/catalog 直接在包根）。
        /// </summary>
        public string PhysicalRoot
        {
            get
            {
                if (ProductProfile.Current.IsHlyy)
                {
                    return PackageRoot;
                }

                return Path.Combine(PackageRoot, "dist", "report-center");
            }
        }

        /// <summary>后端站点物理路径：独立部署目录启用时指向部署目录 backend，否则指向包内 backend。</summary>
        public string BackendPhysicalPath
        {
            get
            {
                if (this.HasSeparateDeployRoot)
                {
                    return Path.Combine(Path.GetFullPath((DeployRoot ?? string.Empty).Trim()), "backend");
                }

                return Path.Combine(PackageRoot, ProductProfile.Current.BackendRelativePath);
            }
        }

        /// <summary>前端静态根目录：nginx server 块 root 指令的目标目录（部署目录启用时指向部署目录 frontend）。</summary>
        public string FrontendPhysicalPath
        {
            get
            {
                if (this.HasSeparateDeployRoot)
                {
                    return Path.Combine(Path.GetFullPath((DeployRoot ?? string.Empty).Trim()), "frontend");
                }

                return Path.Combine(PackageRoot, ProductProfile.Current.FrontendRelativePath);
            }
        }
    }
}
