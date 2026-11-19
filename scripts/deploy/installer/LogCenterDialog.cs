// <copyright file="LogCenterDialog.cs" company="hd-report-center">
// 日志中心对话框：独立于部署流程的日志查看入口——集中列出部署日志、部署台账、后端 stdout、
// 后端应用日志、IIS 访问日志、nginx 错误/访问日志、Windows 事件日志八类，选中即读尾部，
// 支持打开所在目录与一键复制；大文件只读尾部防止卡死界面。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Drawing;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Windows.Forms;

    /// <summary>日志分类项：标题 + 候选文件枚举器；事件日志类无文件，走查询器即时取数。</summary>
    internal sealed class LogCategory
    {
        /// <summary>分类标题（左侧列表显示）。</summary>
        public string Title;

        /// <summary>候选文件枚举器：返回该分类可查看的文件清单（最新在前）；无文件返回空清单。</summary>
        public Func<List<string>> FilesProvider;
    }

    /// <summary>
    /// 日志中心对话框：左侧分类列表 + 中间文件下拉 + 右侧内容区（等宽字体只读），底部提供
    /// "打开所在目录"与"复制内容"；所有文件读取都只取尾部（默认 256KB），保证大日志不卡界面。
    /// 不依赖部署动作，安装器打开即可查看现场全部日志（用户要求的独立看日志功能）。
    /// </summary>
    public sealed class LogCenterDialog : Form
    {
        /// <summary>单文件读取尾部的最大字节数：部署/stdout/访问日志都远小于此，超大也只影响展示不全。</summary>
        private const int TailBytes = 256 * 1024;

        /// <summary>包根目录（部署日志与台账所在）。</summary>
        private readonly string packageRoot;

        /// <summary>后端站点物理路径（stdout 与应用日志所在）。</summary>
        private readonly string backendPath;

        /// <summary>nginx logs 目录（错误/访问日志所在）；未定位到 nginx 时为 null。</summary>
        private readonly string nginxLogsDir;

        /// <summary>DPI 缩放系数（DeviceDpi/96），坐标换算用。</summary>
        private readonly float uiScale;

        private ListBox categoryList;
        private ComboBox fileCombo;
        private TextBox contentBox;
        private Button btnFolder;
        private Button btnCopy;
        private List<LogCategory> categories;
        private List<string> currentFiles = new List<string>();
        private string currentFilePath;

        /// <summary>构造日志中心并完成布局与首分类加载；所有路径允许无效，各分类枚举失败按空处理。</summary>
        /// <param name="packageRoot">安装器包根目录。</param>
        /// <param name="backendPath">后端站点物理路径。</param>
        /// <param name="nginxLogsDir">nginx logs 目录（null=未定位到 nginx，该分类展示空）。</param>
        public LogCenterDialog(string packageRoot, string backendPath, string nginxLogsDir)
        {
            this.packageRoot = packageRoot ?? string.Empty;
            this.backendPath = backendPath ?? string.Empty;
            this.nginxLogsDir = nginxLogsDir;
            this.uiScale = DeviceDpi / 96f;

            // 阶段一：窗体基础属性与 DPI 缩放基准（坐标全部经 SP/SS 换算，125%/150% 不叠字）。
            Text = "日志中心（部署 / 后端 / IIS / nginx / 事件）";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = this.SS(1000, 640);
            ShowInTaskbar = false;

            // 阶段二：左列分类列表 + 文件下拉 + 右侧等宽内容区（深底绿字与部署日志区一致）。
            categoryList = new ListBox
            {
                Location = this.SP(12, 12),
                Size = this.SS(240, 560),
                Font = new Font("Microsoft YaHei UI", 9F),
                IntegralHeight = false
            };
            categoryList.SelectedIndexChanged += OnCategoryChanged;

            fileCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = this.SP(264, 12),
                Size = this.SS(712, 26)
            };
            fileCombo.SelectedIndexChanged += OnFileComboChanged;

            contentBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9F),
                BackColor = Color.FromArgb(24, 24, 24),
                ForeColor = Color.FromArgb(200, 230, 200),
                Location = this.SP(264, 44),
                Size = this.SS(712, 500),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };

            // 阶段三：底部操作按钮（打开所在目录 / 复制内容），锚定右下随窗体缩放。
            btnFolder = new Button
            {
                Text = "打开所在目录",
                Size = this.SS(120, 30),
                Location = this.SP(736, 552),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            btnFolder.Click += OnOpenFolderClick;

            btnCopy = new Button
            {
                Text = "复制内容",
                Size = this.SS(120, 30),
                Location = this.SP(864, 552),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            btnCopy.Click += OnCopyClick;

            Controls.Add(categoryList);
            Controls.Add(fileCombo);
            Controls.Add(contentBox);
            Controls.Add(btnFolder);
            Controls.Add(btnCopy);

            BuildCategories();
            foreach (var category in categories)
            {
                categoryList.Items.Add(category.Title);
            }

            if (categoryList.Items.Count > 0)
            {
                categoryList.SelectedIndex = 0;
            }
        }

        /// <summary>按 96DPI 基准换算像素坐标 X/Y（内部统一走 SP）。</summary>
        /// <param name="x">X 坐标。</param>
        /// <param name="y">Y 坐标。</param>
        /// <returns>缩放后的坐标。</returns>
        private Point SP(int x, int y)
        {
            return new Point(this.S(x), this.S(y));
        }

        /// <summary>按 96DPI 基准换算尺寸。</summary>
        /// <param name="width">宽。</param>
        /// <param name="height">高。</param>
        /// <returns>缩放后的尺寸。</returns>
        private Size SS(int width, int height)
        {
            return new Size(this.S(width), this.S(height));
        }

        /// <summary>按当前 DPI 缩放单个像素值。</summary>
        /// <param name="value">96DPI 基准像素值。</param>
        /// <returns>缩放后的像素值。</returns>
        private int S(int value)
        {
            return (int)Math.Round(value * this.uiScale);
        }

        /// <summary>构建八类日志分类：文件类用枚举器，事件日志类即时查询 wevtutil。</summary>
        private void BuildCategories()
        {
            categories = new List<LogCategory>
            {
                new LogCategory { Title = "1. 部署日志（最近 10 个）", FilesProvider = () => this.ListNewestFiles(Path.Combine(this.packageRoot, "Bootstrap"), "deploy-log-*.log", 10) },
                new LogCategory { Title = "2. 部署台账（每步状态）", FilesProvider = () => this.SingleFile(Path.Combine(this.packageRoot, "Bootstrap", "deploy-state.txt")) },
                new LogCategory { Title = "3. 后端 stdout 日志（ANCM 输出）", FilesProvider = () => this.ListNewestFiles(Path.Combine(this.backendPath, "logs"), "stdout*.log", 20) },
                new LogCategory { Title = "4. 后端应用日志（框架 Logs）", FilesProvider = () => this.ScanBackendAppLogs() },
                new LogCategory { Title = "5. IIS 访问日志（inetpub）", FilesProvider = () => this.ScanIisAccessLogs() },
                new LogCategory { Title = "6. nginx 错误日志", FilesProvider = () => this.SingleFile(this.NginxLogPath("error.log")) },
                new LogCategory { Title = "7. nginx 访问日志", FilesProvider = () => this.SingleFile(this.NginxLogPath("access.log")) },
                new LogCategory { Title = "8. Windows 事件日志（IIS/ANCM/WAS 错误）", FilesProvider = null }
            };
        }

        /// <summary>nginx 日志文件完整路径；未定位到 nginx 返回 null（展示为空并提示）。</summary>
        /// <param name="fileName">error.log / access.log。</param>
        /// <returns>完整路径或 null。</returns>
        private string NginxLogPath(string fileName)
        {
            return string.IsNullOrEmpty(this.nginxLogsDir) ? null : Path.Combine(this.nginxLogsDir, fileName);
        }

        /// <summary>单文件清单：文件存在返回含该文件的清单，否则空清单。</summary>
        /// <param name="path">文件完整路径，可为 null。</param>
        /// <returns>清单。</returns>
        private List<string> SingleFile(string path)
        {
            var files = new List<string>();
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                files.Add(path);
            }

            return files;
        }

        /// <summary>枚举目录下匹配模式的新文件（按最后写入时间倒序，最多 maxCount 个）；目录缺失返回空。</summary>
        /// <param name="directory">目标目录。</param>
        /// <param name="pattern">文件名通配。</param>
        /// <param name="maxCount">最多返回数量。</param>
        /// <returns>文件完整路径清单。</returns>
        private List<string> ListNewestFiles(string directory, string pattern, int maxCount)
        {
            var files = new List<string>();
            try
            {
                if (Directory.Exists(directory))
                {
                    files.AddRange(Directory.GetFiles(directory, pattern)
                        .OrderByDescending(File.GetLastWriteTime)
                        .Take(maxCount));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return files;
        }

        /// <summary>扫描后端框架自有日志目录（Admin.NET/Serilog 常写 backend\Logs\*.log）：两层目录内
        /// 常见日志扩展名按时间倒序取最新 20 个；找不到返回空清单。</summary>
        /// <returns>文件完整路径清单。</returns>
        private List<string> ScanBackendAppLogs()
        {
            var files = new List<string>();
            try
            {
                if (!Directory.Exists(this.backendPath))
                {
                    return files;
                }

                foreach (var logsDirectory in Directory.GetDirectories(this.backendPath, "Logs", SearchOption.AllDirectories))
                {
                    files.AddRange(Directory.GetFiles(logsDirectory, "*.log"));
                    files.AddRange(Directory.GetFiles(logsDirectory, "*.txt"));
                }

                files = files.Distinct().OrderByDescending(File.GetLastWriteTime).Take(20).ToList();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return files;
        }

        /// <summary>扫描 IIS 默认访问日志目录（C:\inetpub\logs\LogFiles 递归 u_ex*.log）取最新 20 个；
        /// 未启用访问日志或自定义位置时返回空清单并靠内容区提示。</summary>
        /// <returns>文件完整路径清单。</returns>
        private List<string> ScanIisAccessLogs()
        {
            var files = new List<string>();
            try
            {
                var logRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"..\inetpub\logs\LogFiles");
                logRoot = Path.GetFullPath(logRoot);
                if (Directory.Exists(logRoot))
                {
                    files.AddRange(Directory.GetFiles(logRoot, "*.log", SearchOption.AllDirectories)
                        .OrderByDescending(File.GetLastWriteTime)
                        .Take(20));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return files;
        }

        /// <summary>分类切换：重建文件下拉并加载首个文件；事件日志类（无文件枚举器）即时查询展示。</summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">事件参数。</param>
        private void OnCategoryChanged(object sender, EventArgs e)
        {
            var index = categoryList.SelectedIndex;
            if (index < 0 || index >= categories.Count)
            {
                return;
            }

            var category = categories[index];
            if (category.FilesProvider == null)
            {
                // 事件日志类：无文件可下拉，即时查询 wevtutil 并展示全文（尽力而为）。
                fileCombo.Visible = false;
                contentBox.Text = DeploymentVerifier.QueryRecentIisEventErrors(8);
                this.currentFilePath = null;
                return;
            }

            fileCombo.Visible = true;
            this.currentFiles = category.FilesProvider() ?? new List<string>();
            fileCombo.Items.Clear();
            foreach (var file in this.currentFiles)
            {
                fileCombo.Items.Add(Path.GetFileName(file) + "　（" + File.GetLastWriteTime(file).ToString("yyyy-MM-dd HH:mm:ss") + "）");
            }

            if (this.currentFiles.Count == 0)
            {
                this.currentFilePath = null;
                btnFolder.Enabled = false;
                contentBox.Text = "（该分类暂无日志文件）\r\n\r\n提示：stdout 日志需勾选“后端 stdout 日志”部署并访问过后端才会生成；"
                    + "nginx 日志需确认“安装根目录”定位正确；IIS 访问日志需站点启用日志且位于默认 inetpub\\logs 目录。";
                return;
            }

            btnFolder.Enabled = true;
            fileCombo.SelectedIndex = 0;
        }

        /// <summary>文件下拉切换：加载选中文件尾部。</summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">事件参数。</param>
        private void OnFileComboChanged(object sender, EventArgs e)
        {
            if (fileCombo.SelectedIndex < 0 || fileCombo.SelectedIndex >= this.currentFiles.Count)
            {
                return;
            }

            this.LoadFileTail(this.currentFiles[fileCombo.SelectedIndex]);
        }

        /// <summary>读取并展示文件尾部（最多 TailBytes 字节），头部注明完整路径与截断说明。</summary>
        /// <param name="path">文件完整路径。</param>
        private void LoadFileTail(string path)
        {
            this.currentFilePath = path;
            try
            {
                using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var tailBytes = (int)Math.Min(TailBytes, stream.Length);
                    stream.Seek(-tailBytes, SeekOrigin.End);
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        var text = reader.ReadToEnd();
                        var truncated = stream.Length > TailBytes ? "（仅显示文件尾部 256KB，完整文件请点“打开所在目录”）" : string.Empty;
                        contentBox.Text = "文件：" + path + "\r\n" + truncated + "\r\n" + new string('=', 60) + "\r\n" + text;
                    }
                }
            }
            catch (IOException ex)
            {
                contentBox.Text = "日志读取失败（可能被运行中的进程占用）：" + ex.Message + "\r\n文件：" + path;
            }
            catch (UnauthorizedAccessException)
            {
                contentBox.Text = "日志读取无权限，请以管理员运行安装器后再试。\r\n文件：" + path;
            }
        }

        /// <summary>打开当前日志所在目录并选中文件（explorer /select）；无当前文件时按钮已禁用。</summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">点击参数。</param>
        private void OnOpenFolderClick(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(this.currentFilePath))
            {
                return;
            }

            try
            {
                Process.Start("explorer.exe", "/select,\"" + this.currentFilePath + "\"");
            }
            catch (Exception ex)
            {
                contentBox.AppendText("\r\n\r\n[打开目录失败] " + ex.Message + "\r\n目录：" + Path.GetDirectoryName(this.currentFilePath));
            }
        }

        /// <summary>复制当前内容区全文到剪贴板；剪贴板被占用改走内容区提示，不抛出。</summary>
        /// <param name="sender">事件来源。</param>
        /// <param name="e">点击参数。</param>
        private void OnCopyClick(object sender, EventArgs e)
        {
            try
            {
                Clipboard.SetText(contentBox.Text);
                btnCopy.Text = "已复制";
                var resetTimer = new Timer { Interval = 2000 };
                resetTimer.Tick += (s, args) =>
                {
                    btnCopy.Text = "复制内容";
                    resetTimer.Stop();
                    resetTimer.Dispose();
                };
                resetTimer.Start();
            }
            catch (Exception ex)
            {
                contentBox.AppendText("\r\n\r\n[复制失败] " + ex.Message);
            }
        }
    }
}
