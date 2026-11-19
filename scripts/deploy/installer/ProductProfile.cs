// <copyright file="ProductProfile.cs" company="hd-report-center">
// 产品档案：同一套安装器源码按编译期符号出两个产品包——hd-report-center-setup（报表中心，行为与
// 档案化之前逐字节一致）与 hd-rational-drug-setup（合理用药，新增配置生成/空库门禁初始化/目录导入
// 三步已验证件）。全部产品差异集中在本文件，其余源码只读档案，不再散落产品字面量。
// </copyright>
namespace HdReportCenter.Setup
{
    /// <summary>
    /// 产品档案（编译期二选一）：报表中心档案保持历史常量原值作为回归基线；合理用药档案按
    /// 交付口径（站点名 hd-rational-drug-api/web、后端 48280、nginx 前端 48290、HLYY_DB_* 环境变量、
    /// 包根即前后端布局）取值。任何新产品接入时在此增加 #if 分支即可，不改部署子系统代码。
    /// </summary>
    public static class ProductProfile
    {
        /// <summary>编译期选中的档案实例（本进程恒定；#if 分支在两份档案间二选一）。</summary>
        public static readonly ProductProfileDefinition Current = BuildCurrent();

#if HDRC_PRODUCT_HLYY
        /// <summary>构建合理用药档案（HDRC_PRODUCT_HLYY 编译符号由 hd-rational-drug-setup.csproj 注入）。</summary>
        private static ProductProfileDefinition BuildCurrent()
        {
            return new ProductProfileDefinition
            {
                IsHlyy = true,
                ProductTitle = "合理用药一键部署",
                ProductShortName = "合理用药",
                DeployKeyword = "hd-rational-drug",
                BackendSiteName = "hd-rational-drug-api",
                FrontendSiteName = "hd-rational-drug-web",
                NginxConfFileName = "hd-rational-drug.conf",
                NginxConfTemplateRelativePath = "deployment\\nginx-frontend.template.conf",
                NginxReloadTaskName = "hd-rational-drug-reload-nginx",
                NginxReloadBatchFileName = "hlyy-reload.cmd",
                DbConnectionStringVariable = "HLYY_DB_CONNECTION_STRING",
                DbPasswordVariable = "HLYY_DB_PASSWORD",
                DbInitializeVariable = null,
                OracleAdminPasswordVariable = null,
                DefaultBackendPort = 48280,
                DefaultNginxListenPort = 48290,
                DefaultDbName = "hd_rational_drug",
                BackendProbePath = "/",
                BackendProbeAcceptsAnyResponse = true,
                SettingsFolderName = "hd-rational-drug-setup",
                SettingsEntropy = "hd-rational-drug-setup::dpapi-entropy::v1",
                BackendRelativePath = "backend",
                FrontendRelativePath = "frontend",
                DatabaseTypeItems = new[] { "SqlServer" },
                RequiredPackageFiles = new[]
                {
                    "backend\\Admin.NET.Web.Entry.exe",
                    "backend\\Admin.NET.Web.Entry.dll",
                    "tools\\catalog-import\\HD.RationalDrug.CatalogImport.exe",
                    "tools\\catalog-import\\HD.RationalDrug.CatalogImport.dll",
                    "frontend\\index.html",
                    "deployment\\App.template.json",
                    "deployment\\JWT.template.json",
                    "deployment\\Cache.template.json",
                    "deployment\\Captcha.template.json",
                    "deployment\\Logging.template.json",
                    "deployment\\Database.template.json",
                    "deployment\\appsettings.template.json",
                    "deployment\\Upload.template.json",
                    "deployment\\EventBus.template.json",
                    "deployment\\OAuth.template.json",
                    "deployment\\DeepSeek.template.json",
                    "catalog\\manifest.json"
                },
                HasReportSchemaChain = false,
                HasCatalogImport = true,
                CatalogImportToolRelativePath = "tools\\catalog-import\\HD.RationalDrug.CatalogImport.exe",
                BaselineTableCount = 128,
                EnvVarSummaryLabel = "HLYY_DB_*",
                StepNames = new[]
                {
                    "部署预检（管理员与数据库凭据）",
                    "包完整性与基础数据自检",
                    "前后端落位（部署目录，同域则零动作）",
                    "生成运行配置（模板渲染，已存在不覆盖）",
                    "数据库连接配置持久化（环境变量 + Database.json）",
                    "空库门禁+维护初始化+Production探活",
                    "基础数据导入（目录准备区，按勾选数据集）",
                    "运行时与 ANCM 预检",
                    "IIS 应用池与站点编排（幂等）",
                    "nginx 前端挂载与自启注册",
                    "防火墙端口放行",
                    "交付验证-后端接口",
                    "交付验证-前端页面与静态资源"
                }
            };
        }
#else
        /// <summary>构建报表中心档案（默认档案；全部取值与档案化之前的硬编码常量逐字一致）。</summary>
        private static ProductProfileDefinition BuildCurrent()
        {
            return new ProductProfileDefinition
            {
                IsHlyy = false,
                ProductTitle = "报表中心一键部署",
                ProductShortName = "报表中心",
                DeployKeyword = "hd-report-center",
                BackendSiteName = "hd-report-center-api",
                FrontendSiteName = "hd-report-center-web",
                NginxConfFileName = "hd-report-center.conf",
                NginxConfTemplateRelativePath = "scripts\\deploy\\nginx\\report-center.conf.template",
                NginxReloadTaskName = "hd-report-center-reload-nginx",
                NginxReloadBatchFileName = "hdrc-reload.cmd",
                DbConnectionStringVariable = "HD_REPORT_CENTER_DB_CONNECTION_STRING",
                DbPasswordVariable = "HD_REPORT_CENTER_DB_PASSWORD",
                DbInitializeVariable = "HD_REPORT_CENTER_DB_INITIALIZE",
                OracleAdminPasswordVariable = "HD_REPORT_CENTER_ORACLE_ADMIN_PASSWORD",
                DefaultBackendPort = 5006,
                DefaultNginxListenPort = 80,
                DefaultDbName = "hd_report_center",
                BackendProbePath = "/api/report-center/features",
                BackendProbeAcceptsAnyResponse = false,
                SettingsFolderName = "hd-report-center-setup",
                SettingsEntropy = "hd-report-center-setup::dpapi-entropy::v1",
                BackendRelativePath = "dist\\report-center\\backend",
                FrontendRelativePath = "dist\\report-center\\frontend",
                DatabaseTypeItems = new[] { "SqlServer", "MySql", "Oracle" },
                RequiredPackageFiles = new[]
                {
                    "start-deploy.ps1",
                    "README-DEPLOY.md",
                    "dist\\report-center\\backend\\Admin.NET.Web.Entry.dll",
                    "dist\\report-center\\frontend\\index.html",
                    "scripts\\deploy\\Deploy-ReportCenterIis.ps1",
                    "scripts\\deploy\\New-ReportCenterNginxConfig.ps1",
                    "scripts\\deploy\\nginx\\report-center.conf.template",
                    "scripts\\database\\Initialize-ReportCenterSqlServer.ps1",
                    "scripts\\database\\Apply-ReportConfigurationSchema.ps1",
                    "scripts\\database\\Apply-ReusableDataAssetSchema.ps1",
                    "scripts\\database\\Initialize-ReportCenterDatabase.ps1"
                },
                HasReportSchemaChain = true,
                HasCatalogImport = false,
                CatalogImportToolRelativePath = null,
                BaselineTableCount = 0,
                EnvVarSummaryLabel = "HD_REPORT_CENTER_DB_*",
                StepNames = new[]
                {
                    "部署预检（管理员与数据库凭据）",
                    "后端 web.config 归一化",
                    "数据库连接配置持久化（环境变量 + Database.json）",
                    "数据库初始化（幂等，已存在自动跳过）",
                    "运行时与 ANCM 预检",
                    "IIS 应用池与站点编排（幂等）",
                    "nginx 前端挂载与自启注册",
                    "防火墙端口放行",
                    "交付验证-后端接口",
                    "交付验证-前端页面与静态资源"
                }
            };
        }
#endif
    }

    /// <summary>
    /// 产品档案定义：一组只读的产品差异字段；安装器各部署子系统经 ProductProfile.Current 只读引用，
    /// 不再回读编译符号，保证部署行为与产品身份单一来源。
    /// </summary>
    public sealed class ProductProfileDefinition
    {
        /// <summary>是否为合理用药档案（true 时启用配置生成/空库门禁初始化/目录导入三步与 CLI 无人值守）。</summary>
        public bool IsHlyy;

        /// <summary>窗体标题与部署摘要里的产品全名（如“报表中心一键部署”）。</summary>
        public string ProductTitle;

        /// <summary>日志文案里的产品简称（如“报表中心”）。</summary>
        public string ProductShortName;

        /// <summary>环境检测按它匹配历史部署对象（IIS 站点/应用池/虚拟目录、nginx 受管注释与 include 摘除正则）。</summary>
        public string DeployKeyword;

        /// <summary>后端 IIS 站点/应用池名（同名）。</summary>
        public string BackendSiteName;

        /// <summary>前端 IIS 站点/应用池名（前端恒由 nginx 托管，名字仅用于环境检测匹配）。</summary>
        public string FrontendSiteName;

        /// <summary>部署脚本独占管理的 nginx server 配置文件名。</summary>
        public string NginxConfFileName;

        /// <summary>包内 nginx server 块模板相对路径（__TOKEN__ 注入方案两产品统一）。</summary>
        public string NginxConfTemplateRelativePath;

        /// <summary>降权 reload 的一次性计划任务名。</summary>
        public string NginxReloadTaskName;

        /// <summary>降权 reload 落在 nginx 安装根的批处理文件名。</summary>
        public string NginxReloadBatchFileName;

        /// <summary>主库连接串环境变量名（机器级/进程级/应用池级三通道共用）。</summary>
        public string DbConnectionStringVariable;

        /// <summary>主库密码环境变量名。</summary>
        public string DbPasswordVariable;

        /// <summary>子进程初始化开关环境变量名；null 表示本产品不使用该通道（合理用药走 HlyyDeployment__AllowSchemaMigration）。</summary>
        public string DbInitializeVariable;

        /// <summary>Oracle DBA 管理员密码环境变量名；null 表示本产品不支持 Oracle（合理用药 v1 仅 SqlServer）。</summary>
        public string OracleAdminPasswordVariable;

        /// <summary>后端 IIS 端口表单默认值。</summary>
        public int DefaultBackendPort;

        /// <summary>nginx 前端端口表单默认值。</summary>
        public int DefaultNginxListenPort;

        /// <summary>数据库名表单默认值。</summary>
        public string DefaultDbName;

        /// <summary>交付验证后端探针路径。</summary>
        public string BackendProbePath;

        /// <summary>true 表示探针接受任意非 IIS 错误页响应（合理用药后端根路径无稳定免费端点）；false 按报表中心 200/401/403 口径。</summary>
        public bool BackendProbeAcceptsAnyResponse;

        /// <summary>配置记忆所在用户目录名（%APPDATA% 下）。</summary>
        public string SettingsFolderName;

        /// <summary>DPAPI 附加熵串（每产品独立；换熵旧密文全部解不开，属产品首次接入时的自由选择）。</summary>
        public string SettingsEntropy;

        /// <summary>包内后端产物相对路径（报表中心 dist\report-center\backend；合理用药为包根 backend）。</summary>
        public string BackendRelativePath;

        /// <summary>包内前端产物相对路径（报表中心 dist\report-center\frontend；合理用药为包根 frontend）。</summary>
        public string FrontendRelativePath;

        /// <summary>库类型下拉可选项（合理用药 v1 仅 SqlServer）。</summary>
        public string[] DatabaseTypeItems;

        /// <summary>包目录完整性必需文件相对路径清单（与各产品打包脚本产物一一对应）。</summary>
        public string[] RequiredPackageFiles;

        /// <summary>true 表示数据库初始化后追加报表两段幂等升级脚本链（Apply-*Schema，仅报表中心）。</summary>
        public bool HasReportSchemaChain;

        /// <summary>true 表示启用基础数据导入步骤与表单数据集勾选（仅合理用药）。</summary>
        public bool HasCatalogImport;

        /// <summary>目录导入工具相对路径；null 表示本产品无该工具。</summary>
        public string CatalogImportToolRelativePath;

        /// <summary>空库基线约定表数（合理用药 128）；0 表示本产品不按表数门禁判定。</summary>
        public int BaselineTableCount;

        /// <summary>摘要与失败文案里的环境变量族标签（如 HD_REPORT_CENTER_DB_*）。</summary>
        public string EnvVarSummaryLabel;

        /// <summary>部署步骤名目录（1 起，与步骤编号一一对应）：台账、步骤选择对话框与编排器共用单一来源。</summary>
        public string[] StepNames;
    }
}
