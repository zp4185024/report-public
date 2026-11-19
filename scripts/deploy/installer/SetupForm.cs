// <copyright file="SetupForm.cs" company="hd-report-center">
// 报表中心一键部署安装器窗体 v2.0.5：表单收集部署参数后直接调用内置 C# 部署编排器（不再生成/调用
// 临时 PowerShell 脚本），日志实时回显；包完整性检测（阻断级）与环境检测（警告级）全量保留；
// 表单输入经 SetupSettingsStore 持久化到用户目录，重开安装器自动回填（密码经 DPAPI 加密）；
// v2.0.4 起 IIS 编排全面改用 appcmd.exe，Microsoft.Web.Administration 嵌入加载链路整体移除；
// v2.0.5 起状态栏支持点击复制完整失败信息，SQL 报错这类长文本现场可直接粘贴反馈。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Drawing;
    using System.Globalization;
    using System.IO;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading.Tasks;
    using System.Windows.Forms;

    /// <summary>
    /// 一键部署主窗体：按“数据库 - 端口 - nginx - 选项”分组填写参数，点击开始后由内置部署编排器
    /// 在后台线程执行（预检 → 数据库 → IIS → nginx → 防火墙 → 摘要）；启动与部署前先做包目录
    /// 完整性检测（阻断级）与目标机现状环境检测（警告级），避免在不完整或不确定的现场上盲跑部署。
    /// </summary>
    public class SetupForm : Form
    {
        private ComboBox cmbDbType;
        private TextBox txtDbServer;
        private TextBox txtDbPort;
        private TextBox txtDbName;
        private TextBox txtDbUser;
        private TextBox txtDbPassword;
        private CheckBox chkRememberPassword;

        /// <summary>基础数据集勾选列表（仅合理用药档案创建与显示；默认全勾选=导入全部数据集）。</summary>
        private CheckedListBox lstCatalogDatasets;

        /// <summary>部署目录输入框（仅合理用药档案创建与显示；留空=与包目录同域包内运行）。</summary>
        private TextBox txtDeployRoot;
        private TextBox txtBackendPort;
        private TextBox txtNginxPort;
        private TextBox txtServerName;
        private TextBox txtNginxPrefix;
        private CheckBox chkOpenFirewall;
        private CheckBox chkPersistPassword;
        private CheckBox chkSkipDatabaseInit;
        private CheckBox chkSkipNginx;
        private CheckBox chkEnableStdoutLog;
        private CheckBox chkDryRun;
        private Button btnDeploy;
        private Button btnEnvCheck;
        private Button btnCopyLog;
        private Button btnStepJournal;
        private Button btnSelectSteps;
        private Button btnLogCenter;

        /// <summary>本次手动勾选的执行步骤序号（1 起）；null=全部步骤（默认），由"选择步骤"对话框设置。</summary>
        private List<int> selectedSteps;
        private Button btnDetectNginx;
        private Button btnBrowseNginx;
        private Label lblStatus;
        private TextBox txtLog;

        /// <summary>状态栏点击复制提示的回退延时器：展示“已复制”提示后定时恢复原文。</summary>
        private Timer statusCopyTimer;

        /// <summary>点击复制提示展示前的状态栏原文，提示结束恢复。</summary>
        private string statusCopyOriginalText;

        /// <summary>点击复制提示展示前的状态栏文字颜色，提示结束恢复。</summary>
        private Color statusCopyOriginalColor;

        /// <summary>部署日志镜像文件写入器（包根 Bootstrap\deploy-log-*.txt）：窗口关闭后日志仍可拷贝回传；创建失败为 null 仅走界面日志。</summary>
        private StreamWriter deployLogFile;

        /// <summary>部署日志镜像文件完整路径：失败反馈与"复制日志"兜底指引使用；创建失败为空串。</summary>
        private readonly string deployLogFilePath = string.Empty;

        /// <summary>最近一次包完整性检测的缺失文件清单；为空表示包目录完整。</summary>
        private readonly List<string> packageMissingFiles = new List<string>();

        /// <summary>启动自检的包完整性结论；true 表示存在缺失项，窗体显示后弹框阻断部署。</summary>
        private bool packageIntegrityFailed;

        /// <summary>
        /// UI 像素缩放系数：manifest 声明系统 DPI 感知后，高分服务器（125%/150%）上 9pt 字体的像素尺寸
        /// 会线性放大，而本窗体全部使用设计期固定像素坐标，必须等比跟进才不会标签压输入框；默认取
        /// DeviceDpi/96，环境变量 HDRC_UI_SCALE 可强制指定倍率，用于疑难显示环境的排障对照。
        /// </summary>
        private readonly float uiScale;

        /// <summary>程序入口：install 子命令进入无人值守安装（仅合理用药档案），否则启用视觉样式、
        /// 挂接全局异常兜底并显示主窗体（IIS 编排经 appcmd.exe，无嵌入程序集钩子）。</summary>
        /// <param name="arguments">命令行参数；首参为 install 时进入 CLI 分支。</param>
        /// <returns>进程退出码（GUI 路径恒 0）。</returns>
        [STAThread]
        public static int Main(string[] arguments)
        {
            if (arguments != null && arguments.Length > 0 && arguments[0] == "install")
            {
                if (!ProductProfile.Current.IsHlyy)
                {
                    Console.WriteLine("本产品安装器未启用无人值守命令行（install 子命令仅合理用药档案提供）。");
                    return 2;
                }

                var rest = new string[arguments.Length - 1];
                Array.Copy(arguments, 1, rest, 0, rest.Length);
                return ConsoleInstaller.Run(rest);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // UI 线程与非 UI 线程的意外异常统一转中文弹窗：现场人员看到英文 JIT 调试框无从下手，只要求截图反馈。
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (sender, e) => ShowUnexpectedError(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
                ShowUnexpectedError(e.ExceptionObject as Exception
                    ?? new Exception(e.ExceptionObject == null ? "未知错误" : e.ExceptionObject.ToString()));

            Application.Run(new SetupForm());
            return 0;
        }

        /// <summary>全局兜底异常提示：展示完整根因链（最内层在前）并指引反馈方式，不抛调用堆栈吓唬现场人员。</summary>
        /// <param name="exception">未处理异常，可能为 null。</param>
        private static void ShowUnexpectedError(Exception exception)
        {
            MessageBox.Show(
                "发生意外错误：" + ExceptionDescriber.DescribeException(exception) +
                "\n请把本弹窗截图连同主窗口日志一起反馈给开发人员。",
                ProductProfile.Current.ProductTitle,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        /// <summary>
        /// 构造窗体：组装各参数分组、日志区与部署按钮，定位到包根目录。
        /// </summary>
        public SetupForm()
        {
            // 阶段零：部署日志落盘文件（包根 Bootstrap\deploy-log-<时间戳>.txt）。所有日志行在写入
            // 界面的同时镜像到该文件并逐行落盘——窗口关了日志还在，现场出问题可直接把文件拷回
            // 或一键复制反馈；落盘失败（如目录只读）静默降级为仅界面日志，不影响部署。
            try
            {
                var bootstrapDir = Path.Combine(Application.StartupPath, "Bootstrap");
                Directory.CreateDirectory(bootstrapDir);
                deployLogFilePath = Path.Combine(bootstrapDir, "deploy-log-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt");
                deployLogFile = new StreamWriter(deployLogFilePath, false, Encoding.UTF8)
                {
                    AutoFlush = true
                };
            }
            catch (Exception)
            {
                deployLogFile = null;
            }

            // 阶段一：窗体基础属性。标题带程序版本（含 build 号，同一 2.0 大版本内多轮迭代也能一眼
            // 确认服务器上跑的是新 exe）与包根路径。
            var version = typeof(SetupForm).Assembly.GetName().Version;
            Text = ProductProfile.Current.ProductTitle + " v" + version.Major + "." + version.Minor + "." + version.Build + " - " + Application.StartupPath;
            Font = new Font("微软雅黑", 9F);
            StartPosition = FormStartPosition.CenterScreen;

            // 阶段二：DPI 缩放系数。系统 DPI 感知进程在高分服务器（125%/150% 缩放）上字体像素尺寸线性放大，
            // 固定像素坐标必须等比跟进才不会标签压输入框；HDRC_UI_SCALE 环境变量可强制倍率供排障对照。
            var scaleOverride = Environment.GetEnvironmentVariable("HDRC_UI_SCALE");
            uiScale = float.TryParse(scaleOverride, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedScale)
                && parsedScale > 0.1
                ? parsedScale
                : DeviceDpi / 96f;

            // 部署目录输入行（仅合理用药档案）：插在 nginx 分组与选项分组之间；报表中心档案恒为 0。
            var deployExtra = ProductProfile.Current.HasCatalogImport ? 78 : 0;

            // 基础数据集勾选区（仅合理用药档案）：插在选项分组与按钮行之间，下方控件整体下移其高度；
            // 报表中心档案恒为 0，全部布局坐标与档案化之前逐像素一致。
            var catalogExtra = ProductProfile.Current.HasCatalogImport ? 168 : 0;

            Size = SS(940, 998 + deployExtra + catalogExtra);

            // 高倍缩放放大后窗体可能高过屏幕工作区（如 1080p@150%），钳到工作区高度，日志区已锚定四边随之收缩。
            var workArea = Screen.PrimaryScreen.WorkingArea;
            if (Height > workArea.Height)
            {
                Size = new Size(Size.Width, workArea.Height);
            }

            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;

            // 阶段三：参数分组与按钮、日志区，坐标全部经 DPI 缩放；行距按宽松标准核定（标题与输入框间距 24px）。
            // v2.0.2 数据库分组新增“记住数据库密码”一行（组高 176 -> 204），下方分组与按钮整体下移 28px。
            var databaseGroup = BuildDatabaseGroup();
            databaseGroup.SetBounds(S(12), S(12), S(900), S(204));
            var portGroup = BuildPortGroup();
            portGroup.SetBounds(S(12), S(226), S(900), S(88));
            var nginxGroup = BuildNginxGroup();
            nginxGroup.SetBounds(S(12), S(324), S(900), S(106));

            // 部署目录分组（仅合理用药档案存在）：插在 nginx 分组之后，选项分组及以下整体下移 deployExtra。
            GroupBox deployGroup = null;
            if (ProductProfile.Current.HasCatalogImport)
            {
                deployGroup = BuildDeployGroup();
                deployGroup.SetBounds(S(12), S(440), S(900), S(68));
            }

            var optionGroup = BuildOptionGroup();
            optionGroup.SetBounds(S(12), S(440 + deployExtra), S(900), S(186));

            // 基础数据集勾选分组（仅合理用药档案存在）：跟随选项分组之后，高度计入 catalogExtra。
            GroupBox catalogGroup = null;
            if (ProductProfile.Current.HasCatalogImport)
            {
                catalogGroup = BuildCatalogGroup();
                catalogGroup.SetBounds(S(12), S(638 + deployExtra), S(900), S(156));
            }

            btnDeploy = new Button
            {
                Text = "开始部署",
                Size = SS(150, 34),
                Location = SP(12, 638 + deployExtra + catalogExtra),
                BackColor = Color.FromArgb(0, 122, 204),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            btnDeploy.Click += OnDeployClick;

            btnEnvCheck = new Button
            {
                Text = "环境检测",
                Size = SS(100, 34),
                Location = SP(170, 638 + deployExtra + catalogExtra)
            };
            btnEnvCheck.Click += OnEnvironmentCheckClick;

            // 复制日志按钮：一键把日志区全文复制到剪贴板，现场出问题可直接粘贴回传；
            // 完整日志另有落盘文件（Bootstrap\deploy-log-*.txt），双通道保证日志可带走。
            btnCopyLog = new Button
            {
                Text = "复制日志",
                Size = SS(100, 34),
                Location = SP(282, 638 + deployExtra + catalogExtra)
            };
            btnCopyLog.Click += OnCopyLogClick;

            // 部署台账按钮：独立功能入口（用户要求"看日志是一个分开的功能"）——读取 Bootstrap\deploy-state.txt
            // 把上次部署每步的状态（RUNNING/DONE/SKIPPED/FAILED）与结论打印到日志区，不部署也能看断在哪步。
            btnStepJournal = new Button
            {
                Text = "部署台账",
                Size = SS(100, 34),
                Location = SP(394, 638 + deployExtra + catalogExtra)
            };
            btnStepJournal.Click += OnStepJournalClick;

            // 选择步骤按钮：弹出步骤勾选列表（用户诉求"手动选到哪里了，而不是必须走一回"）——
            // 只勾选要跑的步骤，重跑时未勾选步骤按上次部署成果跳过（幂等续跑），不必全流程再来一遍。
            btnSelectSteps = new Button
            {
                Text = "选择步骤",
                Size = SS(100, 34),
                Location = SP(506, 638 + deployExtra + catalogExtra)
            };
            btnSelectSteps.Click += OnSelectStepsClick;

            // 日志查看按钮：独立日志中心（用户要求"日志提供查看按钮，把程序的、IIS 的列全"）——
            // 不部署也可用，集中查看部署日志/台账/后端 stdout/后端应用日志/IIS 访问日志/nginx 两类/事件日志。
            btnLogCenter = new Button
            {
                Text = "日志查看",
                Size = SS(100, 34),
                Location = SP(618, 638 + deployExtra + catalogExtra)
            };
            btnLogCenter.Click += OnLogCenterClick;

            // 状态栏独占一行放在按钮下方：按钮右侧横向放长提示会随字体放大溢出，纵向排布不受影响。
            // 部署失败时根因链很长（如 SQL 报错内嵌整段脚本片段），单行展示不全是预期行为，
            // 点击整行即复制完整文本便于现场粘贴反馈；完整根因链同时会写入下方日志区。
            lblStatus = new Label
            {
                Text = "填写参数后点击“开始部署”。Windows 版 nginx 的 reload 会影响本机全部 nginx 实例。",
                AutoSize = true,
                Location = SP(12, 680 + deployExtra + catalogExtra),
                ForeColor = Color.DimGray,
                Cursor = Cursors.Hand
            };
            lblStatus.Click += OnStatusClick;

            statusCopyTimer = new Timer { Interval = 2500 };
            statusCopyTimer.Tick += OnStatusCopyTimerTick;

            txtLog = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9F),
                BackColor = Color.FromArgb(24, 24, 24),
                ForeColor = Color.FromArgb(200, 230, 200),
                Location = SP(12, 705 + deployExtra + catalogExtra),
                Size = SS(900, 240),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom
            };

            // 阶段四：全部控件挂到窗体。
            Controls.Add(databaseGroup);
            Controls.Add(portGroup);
            Controls.Add(nginxGroup);
            if (deployGroup != null)
            {
                Controls.Add(deployGroup);
            }

            Controls.Add(optionGroup);
            if (catalogGroup != null)
            {
                Controls.Add(catalogGroup);
            }

            Controls.Add(btnDeploy);
            Controls.Add(btnEnvCheck);
            Controls.Add(btnCopyLog);
            Controls.Add(btnStepJournal);
            Controls.Add(btnSelectSteps);
            Controls.Add(btnLogCenter);
            Controls.Add(lblStatus);
            Controls.Add(txtLog);

            // 阶段五：启动即自检包目录完整性；缺件在窗体显示后弹框阻断，环境检测按钮仍可用于排查现场。
            packageIntegrityFailed = !RunPackageIntegrityCheck();
            if (ProductProfile.Current.HasCatalogImport)
            {
                LoadCatalogDatasetNames();
            }

            Shown += OnFormShown;
            FormClosing += OnFormClosingSaveSettings;
        }

        /// <summary>
        /// 按 DPI 缩放系数换算单个像素值：只用于固定宽度、固定坐标这类设计期常量；AutoSize 控件的自身
        /// 尺寸跟随字体渲染自动放大，不得对它们二次缩放，否则高倍屏上会反向叠字。
        /// </summary>
        /// <param name="value">96 DPI 设计基准下的像素值。</param>
        /// <returns>当前缩放系数下的实际像素值。</returns>
        private int S(int value)
        {
            return (int)Math.Round(value * uiScale);
        }

        /// <summary>按 DPI 缩放坐标点：包装 Location 赋值场景，省去逐处手写两次 S() 换算。</summary>
        /// <param name="x">设计基准横坐标。</param>
        /// <param name="y">设计基准纵坐标。</param>
        /// <returns>缩放后的坐标点。</returns>
        private Point SP(int x, int y)
        {
            return new Point(S(x), S(y));
        }

        /// <summary>按 DPI 缩放尺寸：包装 Size 赋值场景，省去逐处手写两次 S() 换算。</summary>
        /// <param name="width">设计基准宽度。</param>
        /// <param name="height">设计基准高度。</param>
        /// <returns>缩放后的尺寸。</returns>
        private Size SS(int width, int height)
        {
            return new Size(S(width), S(height));
        }

        /// <summary>
        /// 构建字段标题标签：标题独占一行置于输入框正上方（纵向成对布局），标题渲染再宽也只在自己那一行，
        /// 从布局结构上排除标签与输入框、相邻字段横向叠字的可能。
        /// </summary>
        /// <param name="text">标题文本。</param>
        /// <param name="location">已按 DPI 缩放的位置。</param>
        /// <returns>标签控件。</returns>
        private static Label NewFieldLabel(string text, Point location)
        {
            return new Label { Text = text, AutoSize = true, Location = location };
        }

        /// <summary>
        /// 构建数据库参数分组：库类型下拉、地址、端口、库名、账号与密码框。
        /// </summary>
        /// <returns>装配完成的分组控件。</returns>
        private GroupBox BuildDatabaseGroup()
        {
            // 阶段一：分组容器。字段按“标题一行、输入一行”纵向成对、两行三列排布，列间距 300px 设计值
            // 远大于任何标签的渲染宽度，任何 DPI 缩放下标题都只占自己那一行，不再可能压到输入框。
            var group = new GroupBox { Text = "数据库（首次部署自动建库建表）", Size = SS(900, 204) };

            group.Controls.Add(NewFieldLabel("库类型", SP(14, 26)));
            cmbDbType = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = SP(14, 50),
                Width = S(140)
            };
            cmbDbType.Items.AddRange(ProductProfile.Current.DatabaseTypeItems);
            cmbDbType.SelectedIndex = 0;

            group.Controls.Add(NewFieldLabel("服务器地址", SP(314, 26)));
            txtDbServer = new TextBox { Location = SP(314, 50), Width = S(260) };

            group.Controls.Add(NewFieldLabel("端口", SP(614, 26)));
            txtDbPort = new TextBox { Location = SP(614, 50), Width = S(180), Text = "1433" };

            // 阶段二：第二行字段（数据库名、登录用户、登录密码）；库名默认值取产品档案。
            group.Controls.Add(NewFieldLabel("数据库名", SP(14, 88)));
            txtDbName = new TextBox { Location = SP(14, 112), Width = S(260), Text = ProductProfile.Current.DefaultDbName };

            group.Controls.Add(NewFieldLabel("登录用户", SP(314, 88)));
            txtDbUser = new TextBox { Location = SP(314, 112), Width = S(140) };

            group.Controls.Add(NewFieldLabel("登录密码", SP(614, 88)));
            txtDbPassword = new TextBox { Location = SP(614, 112), Width = S(180), UseSystemPasswordChar = true };

            // 阶段三：记住密码勾选与落盘策略提示。记住密码经 DPAPI 按当前 Windows 用户加密后才写用户目录
            // 配置；不勾选时明文与密文都不落盘，与“持久化密码”（机器级环境变量）相互独立。
            chkRememberPassword = new CheckBox
            {
                Text = "记住数据库密码（本机加密存储）",
                AutoSize = true,
                Location = SP(14, 148)
            };

            group.Controls.Add(new Label
            {
                Text = "密码默认仅写入本次部署进程的环境变量；勾选“记住数据库密码”则经 DPAPI 本机加密存储，勾选“持久化密码”另写机器级环境变量。",
                AutoSize = true,
                Location = SP(14, 178),
                ForeColor = Color.DimGray
            });

            group.Controls.AddRange(new Control[]
            {
                cmbDbType, txtDbServer, txtDbPort, txtDbName, txtDbUser, txtDbPassword, chkRememberPassword
            });
            return group;
        }

        /// <summary>
        /// 构建端口参数分组：IIS 后端端口、nginx 前端端口与 server_name。
        /// </summary>
        /// <returns>装配完成的分组控件。</returns>
        private GroupBox BuildPortGroup()
        {
            // 三列纵向字段对：标题行在上、输入行在下，列间距 240px 设计值宽于任何标题，杜绝横向遮挡。
            var group = new GroupBox { Text = "端口", Size = SS(900, 88) };

            group.Controls.Add(NewFieldLabel("后端 IIS 端口", SP(14, 26)));
            txtBackendPort = new TextBox { Location = SP(14, 50), Width = S(140), Text = ProductProfile.Current.DefaultBackendPort.ToString(CultureInfo.InvariantCulture) };

            group.Controls.Add(NewFieldLabel("nginx 前端端口", SP(254, 26)));
            txtNginxPort = new TextBox { Location = SP(254, 50), Width = S(140), Text = ProductProfile.Current.DefaultNginxListenPort.ToString(CultureInfo.InvariantCulture) };

            group.Controls.Add(NewFieldLabel("server_name（多域名空格分隔）", SP(494, 26)));
            txtServerName = new TextBox { Location = SP(494, 50), Width = S(380), Text = "_" };

            group.Controls.AddRange(new Control[] { txtBackendPort, txtNginxPort, txtServerName });
            return group;
        }

        /// <summary>
        /// 构建 nginx 参数分组：安装根目录（留空自动检测）、检测与浏览按钮。
        /// </summary>
        /// <returns>装配完成的分组控件。</returns>
        private GroupBox BuildNginxGroup()
        {
            var group = new GroupBox { Text = "nginx（机器现网已装的 nginx，原配置只增不改、修改前自动备份）", Size = SS(900, 106) };

            group.Controls.Add(NewFieldLabel("安装根目录", SP(14, 26)));

            // 输入框与检测/浏览按钮同一行：宽度按缩放系数联动增长，按钮贴右侧排布互不侵入。
            txtNginxPrefix = new TextBox { Location = SP(14, 50), Width = S(560) };
            btnDetectNginx = new Button { Text = "检测", Location = SP(582, 49), Size = SS(70, 24) };
            btnDetectNginx.Click += OnDetectNginxClick;
            btnBrowseNginx = new Button { Text = "浏览...", Location = SP(660, 49), Size = SS(80, 24) };
            btnBrowseNginx.Click += OnBrowseNginxClick;

            // 使用说明合并为一行独占输入框下方整行，不再有第二条提示与之挤同一行。
            group.Controls.Add(new Label
            {
                Text = "留空 = 自动检测；会在 nginx 配置目录写入 " + ProductProfile.Current.NginxConfFileName + " 并在主配置 http{} 追加 include，卸载删除两处即可。",
                AutoSize = true,
                Location = SP(14, 84),
                ForeColor = Color.DimGray
            });

            group.Controls.AddRange(new Control[] { txtNginxPrefix, btnDetectNginx, btnBrowseNginx });
            return group;
        }

        /// <summary>
        /// 构建可选项分组：防火墙放行、密码持久化、跳过初始化、跳过 nginx、stdout 日志与干跑预览。
        /// </summary>
        /// <returns>装配完成的分组控件。</returns>
        private GroupBox BuildOptionGroup()
        {
            // 选项竖排逐行排列：长文案复选框在任何字体缩放下都只占自己的一行，彻底消除横向互压。
            var group = new GroupBox { Text = "选项", Size = SS(900, 186) };

            chkOpenFirewall = new CheckBox
            {
                Text = "放行防火墙端口",
                AutoSize = true,
                Location = SP(14, 24),
                Checked = true
            };
            chkPersistPassword = new CheckBox
            {
                Text = "持久化密码为机器级环境变量（服务器重启后仍生效）",
                AutoSize = true,
                Location = SP(14, 50)
            };
            chkSkipDatabaseInit = new CheckBox { Text = "跳过数据库初始化", AutoSize = true, Location = SP(14, 76) };
            chkSkipNginx = new CheckBox { Text = "跳过 nginx", AutoSize = true, Location = SP(14, 102) };
            chkEnableStdoutLog = new CheckBox { Text = "后端 stdout 日志（排障）", AutoSize = true, Location = SP(14, 128) };
            chkDryRun = new CheckBox
            {
                Text = "干跑预览（只执行只读检查并打印计划，不改动系统）",
                AutoSize = true,
                Location = SP(14, 154)
            };

            group.Controls.AddRange(new Control[]
            {
                chkOpenFirewall, chkPersistPassword, chkSkipDatabaseInit, chkSkipNginx, chkEnableStdoutLog, chkDryRun
            });
            return group;
        }

        /// <summary>
        /// 构建部署目录分组（仅合理用药档案调用）：留空=与包目录同域包内运行；填绝对路径则
        /// backend/frontend 落位到该目录运行，配置/IIS 站点/nginx root 全部指向部署目录。
        /// </summary>
        /// <returns>装配完成的分组控件。</returns>
        private GroupBox BuildDeployGroup()
        {
            var group = new GroupBox { Text = "部署目录（运行目录；留空=与包目录同域）", Size = SS(900, 68) };

            txtDeployRoot = new TextBox { Location = SP(14, 24), Width = S(860) };

            group.Controls.Add(new Label
            {
                Text = "填绝对路径（如 D:\\hlyy）：backend/frontend 复制落位到该目录运行，包目录保持交付原态；留空则包内运行。",
                AutoSize = true,
                Location = SP(14, 48),
                ForeColor = Color.DimGray
            });

            group.Controls.Add(txtDeployRoot);
            return group;
        }

        /// <summary>
        /// 构建基础数据集勾选分组（仅合理用药档案调用）：清单来自包内 catalog\manifest.json，
        /// 默认全部勾选=导入全部数据集；全部取消勾选=跳过基础数据导入步骤。
        /// </summary>
        /// <returns>装配完成的分组控件。</returns>
        private GroupBox BuildCatalogGroup()
        {
            var group = new GroupBox { Text = "基础数据（导入目录准备区；知识须经系统内受控发布后生效）", Size = SS(900, 156) };

            lstCatalogDatasets = new CheckedListBox
            {
                CheckOnClick = true,
                IntegralHeight = false,
                Location = SP(14, 26),
                Size = SS(860, 112)
            };

            group.Controls.Add(new Label
            {
                Text = "默认全部勾选；全部取消勾选 = 跳过基础数据导入（可稍后在系统内补导）。",
                AutoSize = true,
                Location = SP(14, 138),
                ForeColor = Color.DimGray
            });

            group.Controls.Add(lstCatalogDatasets);
            return group;
        }

        /// <summary>从包内 catalog\manifest.json 读取数据集名并默认全勾选；清单缺失或解析失败写警告日志。</summary>
        private void LoadCatalogDatasetNames()
        {
            var names = HlyyPackageChecker.LoadDatasetNames(Application.StartupPath);
            if (names.Count == 0)
            {
                AppendLog(CheckSymbols.Warning + " 未从 catalog\\manifest.json 读到基础数据集清单；基础数据导入步骤将跳过。");
                return;
            }

            foreach (var name in names)
            {
                lstCatalogDatasets.Items.Add(name, true);
            }

            AppendLog(CheckSymbols.Pass + " 已载入基础数据集清单：" + names.Count + " 个数据集（默认全部勾选）。");
        }

        /// <summary>
        /// “检测”按钮：按 PATH 与常见安装目录扫描本机 nginx，命中则回填安装根目录。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">事件参数。</param>
        private void OnDetectNginxClick(object sender, EventArgs e)
        {
            var detected = NginxMounter.FindInstallDirectory();
            if (detected == null)
            {
                MessageBox.Show(
                    this,
                    "未检测到 nginx（已扫描 PATH 与 C:\\nginx、D:\\nginx 等常见目录）。请点“浏览”选择含 nginx.exe 的安装根目录。",
                    "未检测到 nginx",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            txtNginxPrefix.Text = detected;
            AppendLog("已检测到 nginx 安装目录：" + detected);
        }

        /// <summary>
        /// “浏览”按钮：选择 nginx.exe，反推其安装根目录回填。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">事件参数。</param>
        private void OnBrowseNginxClick(object sender, EventArgs e)
        {
            using (var dialog = new OpenFileDialog
            {
                Title = "选择 nginx.exe",
                Filter = "nginx.exe|nginx.exe",
                CheckFileExists = true
            })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    txtNginxPrefix.Text = Path.GetDirectoryName(dialog.FileName);
                }
            }
        }

        /// <summary>
        /// “环境检测”按钮：随时可查目标机现状（端口占用、IIS、nginx、.NET 运行时、持久化密码），只读不触发部署。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">事件参数。</param>
        private void OnEnvironmentCheckClick(object sender, EventArgs e)
        {
            RunEnvironmentCheck();
        }

        /// <summary>
        /// 包目录完整性检测（阻断级）：按打包脚本实际产物清单逐项核对包根文件，缺任何一项都拒绝进入部署，
        /// 防止单独拷贝 exe 或解压不完整导致部署在中途随机失败。
        /// </summary>
        /// <returns>true 表示必需文件齐备，可以进入部署；false 表示存在缺失项，部署必须中止。</returns>
        private bool RunPackageIntegrityCheck()
        {
            AppendLog("========== 包目录完整性检测 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ==========");
            var requiredFiles = BuildRequiredPackageFiles();

            // 阶段一：逐项核对包根相对路径，存在打 ✓、缺失打 ✗ 并记入缺失清单。
            var packageRoot = Application.StartupPath;
            packageMissingFiles.Clear();
            foreach (var relativePath in requiredFiles)
            {
                var exists = File.Exists(Path.Combine(packageRoot, relativePath));
                AppendLog((exists ? CheckSymbols.Pass : CheckSymbols.Blocking) + " " + relativePath);
                if (!exists)
                {
                    packageMissingFiles.Add(relativePath);
                }
            }

            // 阶段一点五：前端资源引用核对——index.html 引用的 assets 文件必须在包内齐备。
            // 2026-11-16 现场实测教训：残缺包只有入口页、引用资源全 404，此前检查只验 index.html
            // 存在导致"部署完成但页面白屏"；此项在改动系统之前就把残缺包拦下。
            var frontendRoot = Path.Combine(packageRoot, ProductProfile.Current.FrontendRelativePath);
            var missingAssets = DeploymentVerifier.GetMissingFrontendAssets(frontendRoot);
            foreach (var reference in missingAssets)
            {
                var displayRoot = ProductProfile.Current.FrontendRelativePath.Replace('\\', '/');
                AppendLog(CheckSymbols.Blocking + " 前端资源缺失（index.html 已引用）：" + displayRoot + "/" + reference);
                packageMissingFiles.Add(ProductProfile.Current.FrontendRelativePath + "\\" + reference.Replace('/', '\\'));
            }

            // 阶段二：汇总结论；exe 必须随整包目录运行，缺件要在改动系统前拦下而不是部署中途失败。
            if (packageMissingFiles.Count == 0)
            {
                AppendLog(CheckSymbols.Pass + " 包目录完整性检测通过：" + requiredFiles.Length + " 项必需文件与前端资源引用全部齐备。");
                return true;
            }

            AppendLog(CheckSymbols.Blocking + " 包目录完整性检测未通过，缺失 " + packageMissingFiles.Count + " 项：已拒绝进入部署。");
            return false;
        }

        /// <summary>
        /// 给出部署包根必须存在的文件相对路径清单（产品档案单一来源，与各产品打包脚本的实际产物一一对应）。
        /// </summary>
        /// <returns>包根相对路径数组。</returns>
        private static string[] BuildRequiredPackageFiles()
        {
            // 清单口径按产品档案：报表中心=启动脚本/说明/前后端入口/部署与库脚本/模板；
            // 合理用药=前后端与导入工具入口/全套配置模板/基础数据清单。
            return ProductProfile.Current.RequiredPackageFiles;
        }

        /// <summary>
        /// 包完整性缺失时的统一阻断处理：弹框给出整包解压指引、禁用部署按钮并改写状态栏结论。
        /// </summary>
        private void NotifyPackageIntegrityFailure()
        {
            // 阶段一：拼缺失明细摘要（弹框最多列 8 项，完整清单以日志区为准）。
            var detail = new StringBuilder();
            var shownCount = Math.Min(packageMissingFiles.Count, 8);
            for (var index = 0; index < shownCount; index++)
            {
                detail.AppendLine("· " + packageMissingFiles[index]);
            }

            if (packageMissingFiles.Count > shownCount)
            {
                detail.AppendLine("……等共 " + packageMissingFiles.Count + " 项，完整清单见日志区。");
            }

            // 阶段二：弹框阻断并同步界面状态；保持禁用按钮直到用户补齐整包重新运行。
            MessageBox.Show(
                this,
                "包目录缺少 " + packageMissingFiles.Count + " 个必需文件：\n\n" + detail +
                "\n安装器必须随整包目录运行：请将 zip 完整解压后再运行包根的 exe，不能单独拷贝 exe。",
                "包目录不完整，已阻止部署",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            btnDeploy.Enabled = false;
            lblStatus.Text = "包目录不完整，已阻止部署；请完整解压部署包后重新运行 exe。";
            lblStatus.ForeColor = Color.Red;
        }

        /// <summary>
        /// 环境检测总入口（警告级为主）：依次检测端口占用、IIS 现状、nginx 部署痕迹、.NET 运行时与持久化密码，
        /// 结果统一写日志区并在状态栏给一句话结论；除包目录完整性外任何检测项都不阻断部署。
        /// </summary>
        /// <returns>本次检测的阻断与警告统计。</returns>
        private CheckStatistics RunEnvironmentCheck()
        {
            AppendLog("========== 环境检测 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ==========");
            var stats = new CheckStatistics();

            // 阶段一：逐项只读检测；每项内部自行判定通过/警告并累计计数。
            DetectPortConflicts(stats);
            DetectIisStatus(stats);
            DetectDatabaseConnection(stats);
            DetectNginxStatus(stats);
            DetectDotnetRuntime(stats);
            DetectPersistedDbPassword(stats);

            // 阶段二：状态栏一句话结论；环境检测全部为警告级，用户确认现场后仍可自行决定部署。
            if (stats.Warning == 0)
            {
                lblStatus.Text = "环境检测全部通过，可以开始部署。";
                lblStatus.ForeColor = Color.Green;
                AppendLog("环境检测结论：全部通过，无警告。");
            }
            else
            {
                lblStatus.Text = "环境检测完成：" + stats.Warning + " 项警告（不阻断部署），详见日志区。";
                lblStatus.ForeColor = Color.DarkOrange;
                AppendLog("环境检测结论：" + stats.Warning + " 项警告；警告不阻断部署，请按日志逐条确认现场后再开始。");
            }

            return stats;
        }

        /// <summary>
        /// 端口占用检测：TCP 探测后端端口与 nginx 前端端口是否已有服务监听，命中只警告不阻断
        /// （可能是上次部署遗留的报表中心站点，覆盖式更新会复用；也可能是其他程序占用需换端口）。
        /// </summary>
        /// <param name="stats">检测结果统计容器。</param>
        private void DetectPortConflicts(CheckStatistics stats)
        {
            // 阶段一：解析表单端口；非法值留给部署前的参数校验弹框，此处跳过对应探测避免误报。
            int backendPort;
            int nginxPort;
            var backendPortValid = int.TryParse(txtBackendPort.Text.Trim(), out backendPort)
                && backendPort >= 1 && backendPort <= 65535;
            var nginxPortValid = int.TryParse(txtNginxPort.Text.Trim(), out nginxPort)
                && nginxPort >= 1 && nginxPort <= 65535;

            // 阶段二：逐端口做 127.0.0.1 TCP 握手探测；nginx 端口在勾选“跳过 nginx”时不探测，避免无关告警。
            if (backendPortValid)
            {
                if (TestTcpPortListening(backendPort))
                {
                    stats.Warning++;
                    AppendLog(CheckSymbols.Warning + " " + BuildPortOccupiedWarning(
                        "后端端口",
                        backendPort,
                        "可能是上次部署遗留的 " + ProductProfile.Current.BackendSiteName + " 站点（覆盖式更新会复用），也可能是其他程序占用，请确认。"));
                }
                else
                {
                    AppendLog(CheckSymbols.Pass + " 后端端口 " + backendPort + " 空闲，可由 IIS 绑定。");
                }
            }

            if (nginxPortValid && !chkSkipNginx.Checked)
            {
                if (TestTcpPortListening(nginxPort))
                {
                    stats.Warning++;
                    AppendLog(CheckSymbols.Warning + " " + BuildPortOccupiedWarning(
                        "nginx 前端端口",
                        nginxPort,
                        "可能是已运行的" + ProductProfile.Current.ProductShortName + " nginx（reload 覆盖生效），也可能是其他站点占用，请确认。"));
                }
                else
                {
                    AppendLog(CheckSymbols.Pass + " nginx 前端端口 " + nginxPort + " 空闲。");
                }
            }
        }

        /// <summary>
        /// 对 127.0.0.1 指定端口发起 TCP 握手，1 秒内可连通判定为已有服务监听；连接被拒绝或超时一律视为空闲。
        /// </summary>
        /// <param name="port">待探测的端口号。</param>
        /// <returns>true 表示端口已有服务监听。</returns>
        private static bool TestTcpPortListening(int port)
        {
            using (var client = new TcpClient())
            {
                try
                {
                    var connectTask = client.ConnectAsync("127.0.0.1", port);
                    return connectTask.Wait(1000) && client.Connected;
                }
                catch (SocketException)
                {
                    return false;
                }
                catch (AggregateException)
                {
                    // ConnectAsync 的连接拒绝异常经 Wait 以聚合异常抛出，属“端口空闲”的预期路径。
                    return false;
                }
            }
        }

        /// <summary>
        /// 组装端口占用警告文案：能归属到监听进程时升级为“端口 N 已被 进程名（PID x）监听：原因”，
        /// 归属失败（无监听行、命令超时、进程名不可读）保持原有文案，绝不因归属失败中断环境检测。
        /// </summary>
        /// <param name="portLabel">端口标签（“后端端口”或“nginx 前端端口”）。</param>
        /// <param name="port">端口号。</param>
        /// <param name="reason">占用原因说明（原警告文案冒号后的部分）。</param>
        /// <returns>完整警告文案（不含对错符号前缀）。</returns>
        private static string BuildPortOccupiedWarning(string portLabel, int port, string reason)
        {
            var owner = TryResolvePortOwner(port);
            if (owner == null)
            {
                return portLabel + " " + port + " 已有服务监听：" + reason;
            }

            return portLabel + " " + port + " 已被 " + owner + " 监听：" + reason;
        }

        /// <summary>
        /// 解析监听指定端口的进程归属：先从 netstat -ano -p tcp 的 LISTENING 行取 PID，
        /// 再用 tasklist 反查进程名；任一步失败返回 null，调用方按“解析失败保持原文案”处理。
        /// </summary>
        /// <param name="port">端口号。</param>
        /// <returns>形如“nginx.exe（PID 1234）”的归属描述；解析失败返回 null。</returns>
        private static string TryResolvePortOwner(int port)
        {
            // 阶段一：从 netstat 的 LISTENING 行定位占用该端口的 PID。
            var processId = FindListeningPid(port);
            if (!processId.HasValue)
            {
                return null;
            }

            // 阶段二：按 PID 反查进程名；拿到干净的可读名才升级文案，否则维持原文案。
            var processName = ResolveProcessName(processId.Value);
            if (processName == null)
            {
                return null;
            }

            return processName + "（PID " + processId.Value + "）";
        }

        /// <summary>
        /// 从 netstat -ano -p tcp 输出中找到监听指定端口的 TCP 行并取其 PID：本地地址按最后一个冒号
        /// 切分端口段精确比对（排除 :8080 之类以 80 结尾的端口误命中），只认 LISTENING 状态行。
        /// </summary>
        /// <param name="port">端口号。</param>
        /// <returns>首个命中的 PID；无命中行或 netstat 执行失败返回 null。</returns>
        private static int? FindListeningPid(int port)
        {
            var result = ProcessRunner.Run("netstat.exe", "-ano -p tcp", null, null, 15000);
            if (!result.ExitCode.HasValue)
            {
                return null;
            }

            var portText = port.ToString(CultureInfo.InvariantCulture);
            foreach (var line in result.StandardOutput)
            {
                // 输出行为“Proto LocalAddress ForeignAddress State PID”，表头行与非 TCP 行在列比对中自然跳过。
                var parts = line.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5
                    || !string.Equals(parts[0], "TCP", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(parts[3], "LISTENING", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var localAddress = parts[1];
                var separatorIndex = localAddress.LastIndexOf(':');
                if (separatorIndex < 0
                    || localAddress.Substring(separatorIndex + 1) != portText)
                {
                    continue;
                }

                int processId;
                if (int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out processId))
                {
                    return processId;
                }
            }

            return null;
        }

        /// <summary>
        /// 用 tasklist /FI "PID eq x" /FO CSV /NH 反查进程名：取 CSV 首字段引号内的名称；
        /// 编码乱码（替换符）或未匹配到任务时返回 null，交由调用方维持原文案。
        /// </summary>
        /// <param name="processId">进程号。</param>
        /// <returns>进程名（如 nginx.exe）；解析失败返回 null。</returns>
        private static string ResolveProcessName(int processId)
        {
            var result = ProcessRunner.Run(
                "tasklist.exe",
                "/FI \"PID eq " + processId.ToString(CultureInfo.InvariantCulture) + "\" /FO CSV /NH",
                null,
                null,
                15000);
            if (!result.ExitCode.HasValue || result.ExitCode.Value != 0)
            {
                return null;
            }

            foreach (var line in result.StandardOutput)
            {
                // 命中行为 "nginx.exe","1234",...；PID 无进程时 tasklist 输出“信息: ...”提示行（无引号），自然跳过。
                var trimmed = line.Trim();
                if (trimmed.Length < 2 || trimmed[0] != '"')
                {
                    continue;
                }

                var closingIndex = trimmed.IndexOf('"', 1);
                if (closingIndex < 0)
                {
                    continue;
                }

                var processName = trimmed.Substring(1, closingIndex - 1);
                if (processName.Length == 0)
                {
                    continue;
                }

                // tasklist 按控制台代码页输出而读取按 UTF-8，非 ASCII 进程名可能解码出替换符；
                // 乱码名不如不给名，按解析失败处理保持原文案。
                if (processName.IndexOf('\uFFFD') >= 0)
                {
                    return null;
                }

                return processName;
            }

            return null;
        }

        /// <summary>
        /// 检测本机 IIS 现状（只读，走 appcmd.exe 清单解析）：WAS/W3SVC 服务运行态、报表中心相关的
        /// 站点/应用池/虚拟目录、是否有其他站点占用后端端口；服务停止与清单读取失败时降级为警告并给修复命令。
        /// </summary>
        /// <param name="stats">检测结果统计容器。</param>
        private void DetectIisStatus(CheckStatistics stats)
        {
            var deployer = new IisDeployer();

            // 阶段一：服务运行态先查——服务停止时 appcmd 全列表会静默失败，先给出 net start w3svc 指引。
            stats.Warning += deployer.DetectIisServiceStates(AppendLog);

            // 阶段二：解析后端端口；非法值交由部署前参数校验拦截，此处传 -1 保证绑定比对恒不命中。
            int backendPort;
            if (!int.TryParse(txtBackendPort.Text.Trim(), out backendPort) || backendPort < 1 || backendPort > 65535)
            {
                backendPort = -1;
            }

            // 阶段三：委托 IisDeployer 完成 IIS 现状盘点，命中条目已逐条写日志，这里只回收警告计数。
            stats.Warning += deployer.DetectEnvironmentStatus(backendPort, Application.StartupPath, AppendLog);
        }

        /// <summary>
        /// 数据库连接预检（SqlServer 真连一次，Oracle/MySql 依赖包内驱动留到部署阶段）：按表单参数以
        /// 5 秒短超时连接 master，成功与失败（按错误类别归类为端口无监听/登录失败/超时等可照做的指引）
        /// 都写日志；警告级不阻断。密码未填或参数不全时跳过，交由部署前参数校验兜底。
        /// </summary>
        /// <param name="stats">检测结果统计容器。</param>
        private void DetectDatabaseConnection(CheckStatistics stats)
        {
            // 阶段一：仅 SqlServer 做真连预检（net48 进程内置 SqlClient，Oracle/MySql 驱动在部署阶段加载）。
            if (!string.Equals(cmbDbType.Text, "SqlServer", StringComparison.OrdinalIgnoreCase))
            {
                AppendLog(CheckSymbols.Pass + " 数据库类型 " + cmbDbType.Text + "：连接预检在部署初始化阶段执行（依赖包内驱动）。");
                return;
            }

            // 阶段二：表单关键项不全（含密码未填）时跳过，不误报。
            if (string.IsNullOrWhiteSpace(txtDbServer.Text)
                || string.IsNullOrWhiteSpace(txtDbUser.Text)
                || string.IsNullOrWhiteSpace(txtDbPassword.Text))
            {
                AppendLog(CheckSymbols.Pass + " 数据库连接预检跳过：服务器/账号/密码尚未填全。");
                return;
            }

            int dbPort;
            if (!int.TryParse(txtDbPort.Text.Trim(), out dbPort) || dbPort < 1 || dbPort > 65535)
            {
                AppendLog(CheckSymbols.Pass + " 数据库连接预检跳过：端口非法（部署前参数校验会拦截）。");
                return;
            }

            // 阶段三：真实连接一次并分类呈现结果；失败指引入自 DatabaseBootstrapper 的现场定案套路。
            var guidance = DatabaseBootstrapper.ProbeSqlServerConnection(
                txtDbServer.Text.Trim(), dbPort, txtDbUser.Text.Trim(), txtDbPassword.Text);
            if (guidance == null)
            {
                AppendLog(CheckSymbols.Pass + " 数据库连接预检通过：" + txtDbServer.Text.Trim() + "," + dbPort + " 可达且凭据有效。");
                return;
            }

            stats.Warning++;
            AppendLog(CheckSymbols.Warning + " 数据库连接预检未通过：" + guidance);
        }

        /// <summary>
        /// nginx 现状检测（只读）：定位安装根并核对上次部署的三类痕迹（独立 conf、include 行、备份文件），
        /// 命中即说明这台机器部署过，需明确告知“覆盖式更新 + include 幂等跳过”的行为。
        /// </summary>
        /// <param name="stats">检测结果统计容器。</param>
        private void DetectNginxStatus(CheckStatistics stats)
        {
            // 委托 NginxMounter 完成 nginx 侧盘点；检测不到安装目录或存在部署痕迹都以警告计数表达。
            var mounter = new NginxMounter();
            stats.Warning += mounter.DetectEnvironmentStatus(txtNginxPrefix.Text, AppendLog);
        }

        /// <summary>
        /// .NET 8 Hosting Bundle 预警：检查 dotnet.exe 与 ASP.NET Core 8.x 共享框架目录；
        /// 缺失只警告不阻断，部署运行时预检还会再拦一次并给出明确报错。
        /// </summary>
        /// <param name="stats">检测结果统计容器。</param>
        private void DetectDotnetRuntime(CheckStatistics stats)
        {
            // 阶段一：定位 dotnet.exe，优先 PATH 扫描，再退到 %ProgramFiles%\dotnet 默认装机位置。
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var dotnetExe = FindDotnetExe(programFiles);

            // 阶段二：核对 ASP.NET Core 8.x 共享运行时目录，列举失败按缺失处理交由警告提示。
            var aspNetCoreRuntimeDir = Path.Combine(programFiles, "dotnet", "shared", "Microsoft.AspNetCore.App");
            var hasAspNetCore8 = false;
            try
            {
                hasAspNetCore8 = Directory.Exists(aspNetCoreRuntimeDir)
                    && Directory.GetDirectories(aspNetCoreRuntimeDir, "8.*").Length > 0;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            if (dotnetExe != null && hasAspNetCore8)
            {
                AppendLog(CheckSymbols.Pass + " 已检测到 dotnet 与 ASP.NET Core 8.x 共享运行时：" + dotnetExe);
                return;
            }

            stats.Warning++;
            if (dotnetExe == null)
            {
                AppendLog(CheckSymbols.Warning + " 未检测到 dotnet.exe（PATH 与 %ProgramFiles%\\dotnet 均未命中），请先安装 .NET 8 ASP.NET Core Hosting Bundle。");
                return;
            }

            AppendLog(CheckSymbols.Warning + " dotnet.exe 已安装（" + dotnetExe + "）但缺少 ASP.NET Core 8.x 共享运行时，部署后站点会报 502.5；请安装 .NET 8 ASP.NET Core Hosting Bundle（部署运行时预检会再拦一次）。");
        }

        /// <summary>按 PATH 与 %ProgramFiles%\dotnet 两个位置探测 dotnet.exe，命中返回完整路径，未命中返回 null。</summary>
        /// <param name="programFiles">Program Files 目录。</param>
        /// <returns>dotnet.exe 完整路径，或 null。</returns>
        private static string FindDotnetExe(string programFiles)
        {
            // 形态一：PATH 中直接可用的 dotnet.exe；坏条目跳过不中断扫描。
            var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var directory in pathVariable.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(directory))
                {
                    continue;
                }

                try
                {
                    var candidate = Path.Combine(Environment.ExpandEnvironmentVariables(directory.Trim()), "dotnet.exe");
                    if (File.Exists(candidate))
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

            // 形态二：默认装机位置 %ProgramFiles%\dotnet\dotnet.exe。
            var defaultCandidate = Path.Combine(programFiles, "dotnet", "dotnet.exe");
            return File.Exists(defaultCandidate) ? defaultCandidate : null;
        }

        /// <summary>
        /// 检测机器级环境变量 HD_REPORT_CENTER_DB_PASSWORD 是否已由上次部署持久化；
        /// 只读存在性判定，不回显值本身，命中即提示覆盖语义与重启生效说明。
        /// </summary>
        /// <param name="stats">检测结果统计容器。</param>
        private void DetectPersistedDbPassword(CheckStatistics stats)
        {
            var persisted = Environment.GetEnvironmentVariable(MachineEnvironment.PasswordVariable, EnvironmentVariableTarget.Machine);
            if (!string.IsNullOrEmpty(persisted))
            {
                stats.Warning++;
                AppendLog(CheckSymbols.Warning + " 检测到上次部署持久化的数据库密码环境变量 " + MachineEnvironment.PasswordVariable + "（机器级）；本次勾选“持久化密码”将覆盖它。");
                return;
            }

            AppendLog(CheckSymbols.Pass + " 机器级环境变量 " + MachineEnvironment.PasswordVariable + " 未持久化；如需服务器重启后密码仍生效，请勾选“持久化密码”。");
        }

        /// <summary>窗体首次显示：先静默回填上次部署配置（日志已可写入），再处理包缺失阻断弹框。</summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">事件参数。</param>
        private void OnFormShown(object sender, EventArgs e)
        {
            RestoreSettingsFromUserDirectory();

            if (packageIntegrityFailed)
            {
                NotifyPackageIntegrityFailure();
            }
        }

        /// <summary>
        /// 从用户目录静默回填上次部署配置：配置文件不存在或整体不可读时按首次使用处理（不写日志、不弹框）；
        /// 回填成功后写一行确认日志，密码解密失败在回填内部以警告行提示重新输入。
        /// </summary>
        private void RestoreSettingsFromUserDirectory()
        {
            SetupSettingsSnapshot snapshot;
            if (!SetupSettingsStore.TryLoad(out snapshot))
            {
                return;
            }

            ApplySettingsSnapshot(snapshot);
            AppendLog(CheckSymbols.Pass + " 已恢复上次部署配置（来源：用户目录）。");
        }

        /// <summary>
        /// 把配置快照回填到表单控件：文本/下拉字段非空才覆盖（缺失字段保持设计默认值），
        /// 密码仅在“记住数据库密码”勾选且存在密文时解密回填，解密失败静默置空并提示重输。
        /// </summary>
        /// <param name="snapshot">配置快照。</param>
        private void ApplySettingsSnapshot(SetupSettingsSnapshot snapshot)
        {
            // 阶段一：文本与下拉字段回填；DbType 按下拉项精确匹配，未命中（历史脏数据）保持默认 SqlServer。
            var dbTypeIndex = snapshot.DbType == null ? -1 : cmbDbType.Items.IndexOf(snapshot.DbType);
            if (dbTypeIndex >= 0)
            {
                cmbDbType.SelectedIndex = dbTypeIndex;
            }

            if (!string.IsNullOrEmpty(snapshot.DbServer))
            {
                txtDbServer.Text = snapshot.DbServer;
            }

            if (!string.IsNullOrEmpty(snapshot.DbPort))
            {
                txtDbPort.Text = snapshot.DbPort;
            }

            if (!string.IsNullOrEmpty(snapshot.DbName))
            {
                txtDbName.Text = snapshot.DbName;
            }

            if (!string.IsNullOrEmpty(snapshot.DbUser))
            {
                txtDbUser.Text = snapshot.DbUser;
            }

            if (!string.IsNullOrEmpty(snapshot.BackendPort))
            {
                txtBackendPort.Text = snapshot.BackendPort;
            }

            if (!string.IsNullOrEmpty(snapshot.NginxListenPort))
            {
                txtNginxPort.Text = snapshot.NginxListenPort;
            }

            if (!string.IsNullOrEmpty(snapshot.ServerName))
            {
                txtServerName.Text = snapshot.ServerName;
            }

            if (!string.IsNullOrEmpty(snapshot.NginxPrefix))
            {
                txtNginxPrefix.Text = snapshot.NginxPrefix;
            }

            if (!string.IsNullOrEmpty(snapshot.DeployRoot) && txtDeployRoot != null)
            {
                txtDeployRoot.Text = snapshot.DeployRoot;
            }

            // 阶段二：复选框按存储值回填；密码密文仅在记住勾选时解密，失败提示重输（明文与密文都不落默认框）。
            chkOpenFirewall.Checked = snapshot.OpenFirewallPorts;
            chkPersistPassword.Checked = snapshot.PersistDbEnvironment;
            chkSkipDatabaseInit.Checked = snapshot.SkipDatabaseInit;
            chkSkipNginx.Checked = snapshot.SkipNginx;
            chkEnableStdoutLog.Checked = snapshot.EnableStdoutLog;
            chkDryRun.Checked = snapshot.DryRun;
            chkRememberPassword.Checked = snapshot.RememberDbPassword;
            if (snapshot.RememberDbPassword && !string.IsNullOrEmpty(snapshot.DbPasswordEncrypted))
            {
                string password;
                if (SetupSettingsStore.TryDecryptPasswordFromBase64(snapshot.DbPasswordEncrypted, out password))
                {
                    txtDbPassword.Text = password;
                }
                else
                {
                    AppendLog(CheckSymbols.Warning + " 记住的密码无法在本机解密，请重新输入。");
                }
            }
        }

        /// <summary>读取当前表单输入组装配置快照：密码仅在勾选“记住数据库密码”时加密携带，未勾选绝不落盘。</summary>
        /// <returns>与表单当前状态一致的配置快照。</returns>
        private SetupSettingsSnapshot BuildSettingsSnapshot()
        {
            // 阶段一：文本与布尔字段逐项读取；端口/路径保持原文，格式校验仍由部署前参数校验统一把关。
            var snapshot = new SetupSettingsSnapshot
            {
                DbType = cmbDbType.Text,
                DbServer = txtDbServer.Text,
                DbPort = txtDbPort.Text,
                DbName = txtDbName.Text,
                DbUser = txtDbUser.Text,
                BackendPort = txtBackendPort.Text,
                NginxListenPort = txtNginxPort.Text,
                ServerName = txtServerName.Text,
                NginxPrefix = txtNginxPrefix.Text,
                DeployRoot = txtDeployRoot == null ? string.Empty : txtDeployRoot.Text,
                RememberDbPassword = chkRememberPassword.Checked,
                OpenFirewallPorts = chkOpenFirewall.Checked,
                PersistDbEnvironment = chkPersistPassword.Checked,
                SkipDatabaseInit = chkSkipDatabaseInit.Checked,
                SkipNginx = chkSkipNginx.Checked,
                EnableStdoutLog = chkEnableStdoutLog.Checked,
                DryRun = chkDryRun.Checked
            };

            // 阶段二：勾选记住密码时把当前密码加密为 DPAPI 密文放入快照；未勾选时密文字段保持 null。
            if (chkRememberPassword.Checked)
            {
                snapshot.DbPasswordEncrypted = SetupSettingsStore.EncryptPasswordToBase64(txtDbPassword.Text);
            }

            return snapshot;
        }

        /// <summary>静默保存当前表单配置：存储层内部已吞掉全部 IO 异常，此处再兜底一层保证任何路径不抛。</summary>
        private void SaveSettingsQuietly()
        {
            try
            {
                SetupSettingsStore.Save(BuildSettingsSnapshot());
            }
            catch (Exception)
            {
                // 配置记忆是增强体验，保存失败绝不影响部署或关闭流程。
            }
        }

        /// <summary>
        /// 窗体关闭（用户关闭或程序退出）时收尾：停掉状态栏复制提示的回退计时器（避免窗体释放后
        /// 计时器再触发触碰已释放控件）、关闭部署日志落盘文件（保证日志完整落盘可拷回）、
        /// 静默保存当前表单配置（失败不弹框、不阻断关闭）。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">关闭参数（不取消关闭）。</param>
        private void OnFormClosingSaveSettings(object sender, FormClosingEventArgs e)
        {
            statusCopyTimer.Stop();
            if (deployLogFile != null)
            {
                try
                {
                    deployLogFile.Flush();
                    deployLogFile.Dispose();
                }
                catch (Exception)
                {
                    // 落盘文件关闭失败不影响退出；此前已逐行 flush，日志仍基本完整。
                }

                deployLogFile = null;
            }

            SaveSettingsQuietly();
        }

        /// <summary>
        /// “开始部署”按钮：先复核包目录完整性（阻断）并自动跑环境检测（警告），再校验输入、
        /// 组装部署参数并交由内置部署编排器在后台线程执行；全程不生成、不调用任何 PowerShell 脚本。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">事件参数。</param>
        private void OnDeployClick(object sender, EventArgs e)
        {
            // 阶段一：目录完整性复核与环境现状检测；阻断即中止，警告仅写入日志供用户确认。
            if (!RunPackageIntegrityCheck())
            {
                NotifyPackageIntegrityFailure();
                return;
            }

            RunEnvironmentCheck();

            // 点击部署即静默记忆当前表单配置（无论后续部署成败），下次打开安装器免重填。
            SaveSettingsQuietly();

            // 阶段二：校验并组装部署参数；校验失败时弹框提示，不启动部署。
            var options = BuildDeploymentOptions();
            if (options == null)
            {
                return;
            }

            // 阶段三：密码仅写本进程环境变量（随子进程继承、随进程消亡），数据库引导器与机器级持久化统一从这里读取。
            var password = txtDbPassword.Text;
            if (!options.SkipDatabaseInit && password.Length > 0)
            {
                Environment.SetEnvironmentVariable(MachineEnvironment.PasswordVariable, password, EnvironmentVariableTarget.Process);
            }

            // 阶段四：切换界面为部署中状态，后台线程执行编排；日志回调统一投递回 UI 线程。
            btnDeploy.Enabled = false;
            btnDeploy.Text = "部署中...";
            lblStatus.Text = "部署进行中，日志见下方；请勿关闭本窗口。";
            AppendLog("========== 部署开始 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ==========");

            var orchestrator = new DeploymentOrchestrator();
            var runSelection = selectedSteps == null ? null : new HashSet<int>(selectedSteps);
            if (runSelection != null)
            {
                AppendLog("[步骤选择] 本次仅执行勾选的 " + runSelection.Count + "/" + DeploymentOrchestrator.TotalStepCount
                    + " 步，未勾选步骤按上次部署成果跳过（幂等续跑）。");
            }

            Task.Run(() =>
            {
                try
                {
                    orchestrator.Run(options, AppendLogThreadSafe, ConfirmOnUiThread, runSelection);
                    FinishDeployment(null);
                }
                catch (Exception ex)
                {
                    FinishDeployment(ex);
                }
            });
        }

        /// <summary>
        /// 部署线程向 UI 线程征询用户拍板（如接管非提权 nginx）：投递回 UI 线程弹主窗体模态框并阻塞
        /// 部署线程等待选择；窗体已关闭或投递失败时按拒绝处理，避免关闭瞬间弹框或抛对象已释放异常。
        /// </summary>
        /// <param name="text">确认弹窗文本。</param>
        /// <returns>true 表示用户确认。</returns>
        private bool ConfirmOnUiThread(string text)
        {
            if (IsDisposed || Disposing)
            {
                return false;
            }

            try
            {
                var confirmed = false;
                Invoke((Action)(() =>
                {
                    confirmed = MessageBox.Show(this, text, "部署确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                }));
                return confirmed;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        /// <summary>读取基础数据集勾选清单（仅合理用药档案）：全部未勾选返回 null 表示跳过导入步骤。</summary>
        /// <returns>勾选的数据集名清单；报表中心档案或未勾选任何项时为 null。</returns>
        private List<string> CollectSelectedCatalogDatasets()
        {
            if (!ProductProfile.Current.HasCatalogImport || lstCatalogDatasets == null)
            {
                return null;
            }

            var picked = new List<string>();
            foreach (var item in lstCatalogDatasets.CheckedItems)
            {
                picked.Add(item as string ?? item.ToString());
            }

            return picked;
        }

        /// <summary>
        /// 校验表单并组装部署参数对象；校验失败返回 null（已弹框提示）。
        /// </summary>
        /// <returns>部署参数对象，或 null 表示校验未通过。</returns>
        private DeploymentOptions BuildDeploymentOptions()
        {
            // 阶段一：逐项校验必填与数字格式，第一时间弹框定位到出错字段；dbPort 预置常规端口兜底跳过初始化场景。
            int backendPort;
            int nginxPort;
            var dbPort = 1433;
            if (!int.TryParse(txtBackendPort.Text.Trim(), out backendPort)
                || backendPort < 1 || backendPort > 65535)
            {
                MessageBox.Show(this, "后端 IIS 端口必须是 1-65535 的数字。", "参数有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }

            if (!int.TryParse(txtNginxPort.Text.Trim(), out nginxPort)
                || nginxPort < 1 || nginxPort > 65535)
            {
                MessageBox.Show(this, "nginx 前端端口必须是 1-65535 的数字。", "参数有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }

            // 部署目录（仅合理用药档案）：非空必须是绝对路径（v3 同款校验口径）。
            var deployRoot = txtDeployRoot == null ? string.Empty : txtDeployRoot.Text.Trim().TrimEnd('\\');
            if (deployRoot.Length > 0 && !Path.IsPathRooted(deployRoot))
            {
                MessageBox.Show(this, "部署目录必须是绝对路径（如 D:\\hlyy）。", "参数有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }

            var skipDatabaseInit = chkSkipDatabaseInit.Checked;
            if (!skipDatabaseInit)
            {
                if (string.IsNullOrWhiteSpace(txtDbServer.Text)
                    || string.IsNullOrWhiteSpace(txtDbUser.Text))
                {
                    MessageBox.Show(this, "请填写数据库服务器地址与登录用户。", "参数有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return null;
                }

                if (!int.TryParse(txtDbPort.Text.Trim(), out dbPort) || dbPort < 1 || dbPort > 65535)
                {
                    MessageBox.Show(this, "数据库端口必须是 1-65535 的数字。", "参数有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return null;
                }

                if (string.IsNullOrWhiteSpace(txtDbPassword.Text))
                {
                    MessageBox.Show(this, "请填写数据库登录密码（密码只经环境变量传递，不写命令行）。", "参数有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return null;
                }
            }

            // 阶段二：组装参数对象。库类型按下拉文本映射，Oracle 专项参数暂由环境变量补充（安装器表单不展开）。
            ReportDatabaseType dbType;
            switch (cmbDbType.Text)
            {
                case "MySql":
                    dbType = ReportDatabaseType.MySql;
                    break;
                case "Oracle":
                    dbType = ReportDatabaseType.Oracle;
                    break;
                default:
                    dbType = ReportDatabaseType.SqlServer;
                    break;
            }

            return new DeploymentOptions
            {
                PackageRoot = Application.StartupPath.TrimEnd('\\'),
                BackendPort = backendPort,
                NginxListenPort = nginxPort,
                ServerName = string.IsNullOrWhiteSpace(txtServerName.Text) ? "_" : txtServerName.Text.Trim(),
                DbType = dbType,
                DbServer = txtDbServer.Text.Trim(),
                DbPort = dbPort,
                DbName = txtDbName.Text.Trim(),
                DbUser = txtDbUser.Text.Trim(),
                NginxPrefix = txtNginxPrefix.Text.Trim().TrimEnd('\\'),
                SkipDatabaseInit = skipDatabaseInit,
                SkipNginx = chkSkipNginx.Checked,
                PersistDbEnvironmentToMachine = chkPersistPassword.Checked,
                EnableStdoutLog = chkEnableStdoutLog.Checked,
                OpenFirewallPorts = chkOpenFirewall.Checked,
                DryRun = chkDryRun.Checked,
                DeployRoot = deployRoot,
                SelectedCatalogDatasets = CollectSelectedCatalogDatasets()
            };
        }

        /// <summary>
        /// 跨线程追加部署日志：编排器在后台线程运行，日志行统一投递回 UI 线程写入日志框；
        /// 窗体已关闭时静默丢弃，避免关闭窗口瞬间抛对象已释放异常。
        /// </summary>
        /// <param name="line">日志行。</param>
        private void AppendLogThreadSafe(string line)
        {
            if (IsDisposed || Disposing)
            {
                return;
            }

            if (txtLog.InvokeRequired)
            {
                txtLog.BeginInvoke((Action)(() => AppendLog(line)));
                return;
            }

            AppendLog(line);
        }

        /// <summary>
        /// 部署结束（成功或失败）：投递回 UI 线程恢复按钮与状态栏，并按结果给出结论日志。
        /// </summary>
        /// <param name="error">部署失败异常；null 表示成功。</param>
        private void FinishDeployment(Exception error)
        {
            if (IsDisposed || Disposing)
            {
                return;
            }

            // UI 控件只允许在 UI 线程触碰；本方法由后台线程调用，统一投递。
            BeginInvoke((Action)(() =>
            {
                if (error == null)
                {
                    AppendLog("========== 部署完成 ==========");
                    lblStatus.Text = "部署完成。请按日志末尾摘要核对访问地址。";
                    lblStatus.ForeColor = Color.Green;
                }
                else
                {
                    // 日志区输出完整根因链（最内层根因在前），状态栏保持单行简讯便于截图反馈；
                    // 同时给出落盘日志文件路径，现场可直接拷回整份日志给支持人员。
                    AppendLog("========== 部署失败：" + ExceptionDescriber.DescribeException(error) + " ==========");
                    AppendLog("请根据上方日志排查后重试；幂等设计支持直接重新部署。");
                    if (deployLogFilePath.Length > 0)
                    {
                        AppendLog("完整部署日志文件（可直接拷回反馈）：" + deployLogFilePath);
                    }

                    lblStatus.Text = "部署失败：" + error.Message;
                    lblStatus.ForeColor = Color.Red;
                }

                btnDeploy.Enabled = true;
                btnDeploy.Text = "开始部署";
            }));
        }

        /// <summary>
        /// 追加一行日志到日志框并滚动到底部；必须在 UI 线程调用（内部不做线程判定）。
        /// 同步镜像一行到落盘文件（逐行 flush，窗口关闭后日志文件仍完整可拷回）；落盘异常时
        /// 静默停用文件镜像，不影响界面日志与部署流程。
        /// </summary>
        /// <param name="line">日志内容。</param>
        private void AppendLog(string line)
        {
            txtLog.AppendText(line + Environment.NewLine);
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.ScrollToCaret();

            if (deployLogFile != null)
            {
                try
                {
                    deployLogFile.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + line);
                    deployLogFile.Flush();
                }
                catch (Exception)
                {
                    deployLogFile = null;
                }
            }
        }

        /// <summary>
        /// “复制日志”按钮：把日志区全文复制到剪贴板供现场直接粘贴回传；与落盘文件双通道保证
        /// 日志可带走。日志区无内容或剪贴板被占用时在状态栏给出指引，不改日志区内容。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">点击参数。</param>
        private void OnCopyLogClick(object sender, EventArgs e)
        {
            if (txtLog.TextLength == 0)
            {
                lblStatus.Text = "日志区还没有内容，先执行环境检测或部署再复制。";
                lblStatus.ForeColor = Color.DimGray;
                return;
            }

            try
            {
                Clipboard.SetText(txtLog.Text);
                lblStatus.Text = "已复制全部部署日志，可直接粘贴反馈；日志文件另存于 " + deployLogFilePath;
                lblStatus.ForeColor = Color.Green;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                lblStatus.Text = "复制失败：剪贴板被其他程序占用，请稍后重试或从 " + deployLogFilePath + " 直接拷取日志文件。";
                lblStatus.ForeColor = Color.Red;
            }
        }

        /// <summary>
        /// 状态栏点击复制：SQL 报错这类失败信息会内嵌整段脚本片段，状态栏单行展示不全且 Label 文本
        /// <summary>
        /// “日志查看”按钮：打开日志中心对话框（独立功能，不部署也可用）——集中查看部署日志、部署台账、
        /// 后端 stdout、后端应用日志、IIS 访问日志、nginx 错误/访问日志、Windows 事件日志八类；
        /// nginx 日志目录按表单定位（自动检测失败时对应分类展示为空，不阻断）。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">点击参数。</param>
        private void OnLogCenterClick(object sender, EventArgs e)
        {
            // 阶段一：尽力定位 nginx logs 目录（表单指定优先，自动检测兜底）；失败不影响其余七类。
            string nginxLogsDir = null;
            try
            {
                var nginx = new NginxMounter().ResolveInstall(txtNginxPrefix.Text);
                nginxLogsDir = Path.Combine(nginx.Prefix, "logs");
            }
            catch (InvalidOperationException)
            {
                AppendLog("[日志中心] 未定位到 nginx 安装目录，nginx 两类日志分类将为空（其余分类不受影响）。");
            }

            // 阶段二：打开日志中心；后端路径按产品档案推导，与部署编排使用同一口径。
            var backendPath = Path.Combine(Application.StartupPath, ProductProfile.Current.BackendRelativePath);
            using (var dialog = new LogCenterDialog(Application.StartupPath, backendPath, nginxLogsDir))
            {
                dialog.ShowDialog(this);
            }
        }

        /// <summary>
        /// “选择步骤”按钮：弹出 10 步勾选对话框（默认全选），确定后记录勾选集并在状态栏回显；
        /// “开始部署”只执行勾选步骤，未勾选步骤按上次部署成果跳过（幂等续跑）——手动续跑的入口。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">点击参数。</param>
        private void OnSelectStepsClick(object sender, EventArgs e)
        {
            // 阶段一：构建勾选对话框——全选默认，步骤名取编排器 StepNames 单一来源，防两处口径漂移。
            var dialog = new Form
            {
                Text = "选择本次执行的步骤",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false,
                MaximizeBox = false,
                StartPosition = FormStartPosition.CenterParent,
                ClientSize = SS(520, 420),
                ShowInTaskbar = false
            };

            var checklist = new CheckedListBox
            {
                CheckOnClick = true,
                Location = SP(14, 12),
                Size = SS(492, 320),
                Font = new Font("Microsoft YaHei UI", 9F)
            };
            for (var stepNo = 0; stepNo < DeploymentOrchestrator.StepNames.Length; stepNo++)
            {
                checklist.Items.Add((stepNo + 1) + ". " + DeploymentOrchestrator.StepNames[stepNo], selectedSteps == null || selectedSteps.Contains(stepNo + 1));
            }

            var btnAll = new Button { Text = "全选", Size = SS(90, 30), Location = SP(14, 344) };
            btnAll.Click += (s, args) =>
            {
                for (var index = 0; index < checklist.Items.Count; index++)
                {
                    checklist.SetItemChecked(index, true);
                }
            };

            var btnOk = new Button { Text = "确定", Size = SS(90, 30), Location = SP(316, 374), BackColor = Color.FromArgb(0, 122, 204), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            var btnCancel = new Button { Text = "取消", Size = SS(90, 30), Location = SP(416, 374) };
            var confirmed = false;
            btnOk.Click += (s, args) =>
            {
                confirmed = true;
                dialog.Close();
            };
            btnCancel.Click += (s, args) => dialog.Close();

            dialog.Controls.Add(checklist);
            dialog.Controls.Add(btnAll);
            dialog.Controls.Add(btnOk);
            dialog.Controls.Add(btnCancel);
            dialog.ShowDialog(this);

            // 阶段二：确定后落地勾选集（全选等价于恢复默认“全部”），按钮与状态栏回显本次执行范围。
            if (!confirmed)
            {
                return;
            }

            var picked = new List<int>();
            for (var index = 0; index < checklist.Items.Count; index++)
            {
                if (checklist.GetItemChecked(index))
                {
                    picked.Add(index + 1);
                }
            }

            var totalStepCount = DeploymentOrchestrator.StepNames.Length;
            selectedSteps = picked.Count == totalStepCount ? null : picked;
            var summary = selectedSteps == null ? "全部 " + totalStepCount + " 步" : picked.Count + " 步（第 " + string.Join("、", picked) + " 步）";
            btnSelectSteps.Text = "步骤 " + picked.Count + "/" + totalStepCount;
            lblStatus.Text = "本次将执行：" + summary + "；未勾选步骤按上次部署成果跳过。";
            AppendLog("[步骤选择] 本次执行范围：" + summary);
        }

        /// <summary>
        /// “部署台账”按钮（独立功能入口，不部署也可用）：读取 Bootstrap\deploy-state.txt 把上次部署的
        /// 逐步状态与结论打印到日志区，并在状态栏给一句“上次断在哪一步”的结论；无台账时提示先部署一次。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">点击参数。</param>
        private void OnStepJournalClick(object sender, EventArgs e)
        {
            // 阶段一：定位台账文件并整体打印到日志区；无台账（从未部署）直接提示并返回。
            var statePath = Path.Combine(Application.StartupPath, "Bootstrap", "deploy-state.txt");
            AppendLog("========== 部署台账 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ==========");
            if (!File.Exists(statePath))
            {
                AppendLog("未找到部署台账：" + statePath);
                AppendLog("还没有部署记录；执行一次部署后，这里会逐步展示“跑到第几步、卡在哪一步”。");
                lblStatus.Text = "还没有部署台账，先执行一次部署。";
                return;
            }

            // 阶段二：逐行回放台账，同时摘出残留的 RUNNING 行（中断步）与 RESULT 结论行供状态栏总结。
            AppendLog("台账文件：" + statePath);
            var runningStepName = string.Empty;
            var lastResult = string.Empty;
            try
            {
                foreach (var line in System.IO.File.ReadAllLines(statePath, System.Text.Encoding.UTF8))
                {
                    AppendLog("  " + line);
                    if (line.Contains("\tRUNNING\t"))
                    {
                        var parts = line.Split('\t');
                        runningStepName = parts.Length > 2 ? parts[2] : string.Empty;
                    }

                    if (line.StartsWith("RESULT", StringComparison.Ordinal))
                    {
                        lastResult = line;
                    }
                }
            }
            catch (IOException ex)
            {
                AppendLog("台账读取失败：" + ex.Message);
                return;
            }

            // 阶段三：状态栏一句话结论——部署中断在 RUNNING 行（正常结束的部署不会残留 RUNNING）。
            if (runningStepName.Length > 0)
            {
                lblStatus.Text = "上次部署中断在步骤【" + runningStepName + "】；各阶段幂等，可直接重跑续做。";
            }
            else if (lastResult.Length > 0)
            {
                var parts = lastResult.Split('\t');
                lblStatus.Text = "上次部署" + (parts.Length > 1 ? parts[1] : string.Empty)
                    + (parts.Length > 2 && parts[2].Length > 0 ? "：" + parts[2] : "。");
            }
            else
            {
                lblStatus.Text = "台账已输出到日志区。";
            }
        }

        /// <summary>
        /// 状态栏点击复制：状态栏是 Label 无法选中，点击整行把当前状态文本复制到剪贴板，现场可直接粘贴反馈；
        /// 提示期间再点击时复制的仍是复制前原文，避免把提示文案本身复制出去。剪贴板被其他进程占用时改走
        /// 日志区提示，不改动状态栏。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">点击参数。</param>
        private void OnStatusClick(object sender, EventArgs e)
        {
            var text = statusCopyTimer.Enabled ? statusCopyOriginalText : lblStatus.Text;
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            try
            {
                Clipboard.SetText(text);
                if (!statusCopyTimer.Enabled)
                {
                    statusCopyOriginalText = lblStatus.Text;
                    statusCopyOriginalColor = lblStatus.ForeColor;
                }

                lblStatus.Text = "已复制到剪贴板，可直接粘贴反馈；完整根因见下方日志区。";
                lblStatus.ForeColor = Color.Green;
                statusCopyTimer.Start();
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                AppendLog("状态栏复制失败：剪贴板被其他程序占用，请稍后重试或直接从日志区选择复制。");
            }
        }

        /// <summary>
        /// 复制提示回退：提示展示约 2.5 秒后停止计时并恢复复制前的原文与颜色，
        /// 避免提示文案一直顶替真正的状态信息。
        /// </summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">计时参数。</param>
        private void OnStatusCopyTimerTick(object sender, EventArgs e)
        {
            statusCopyTimer.Stop();
            lblStatus.Text = statusCopyOriginalText;
            lblStatus.ForeColor = statusCopyOriginalColor;
        }
    }
}
