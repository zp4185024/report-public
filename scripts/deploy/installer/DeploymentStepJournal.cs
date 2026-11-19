// <copyright file="DeploymentStepJournal.cs" company="hd-report-center">
// 部署步骤台账：把"一键部署"的每个阶段显式记录到 Bootstrap\deploy-state.txt——记录跑到第几步、
// 卡在哪一步、每步耗时与失败摘要；配合各阶段幂等语义，重跑时已完成步骤只做检查秒过，不再"断了全重来"。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;

    /// <summary>
    /// 部署步骤台账（每次部署一份，覆盖重写）：部署开始时先回放上一份台账的失败结论到部署日志，
    /// 再重建本次台账；各阶段由编排器经 Record 系列方法写入，写入失败静默降级不影响部署主流程。
    /// 行式存储（Tab 分隔），现场可直接用记事本查看。
    /// </summary>
    public sealed class DeploymentStepJournal
    {
        /// <summary>台账固定路径（包根 Bootstrap\deploy-state.txt）；bootstrapDirectory 为 null 时不落盘。</summary>
        private readonly string stateFilePath;

        /// <summary>步骤总数，用于进度展示（第 N/共 M 步）。</summary>
        private readonly int totalSteps;

        /// <summary>部署日志回调：步骤完成/跳过/失败的回显通道。</summary>
        private readonly Action<string> log;

        /// <summary>
        /// 构造台账并回放上一份：存在旧台账时把"上次停在哪步、失败摘要"写入部署日志（用户要求的
        /// "记录到哪步、哪步有问题"），随后重建本次台账文件；目录或文件操作失败静默跳过。
        /// </summary>
        /// <param name="bootstrapDirectory">包根 Bootstrap 目录；null 表示不落盘（仅内存）。</param>
        /// <param name="totalSteps">步骤总数。</param>
        /// <param name="log">部署日志回调（同时用于台账回显）。</param>
        public DeploymentStepJournal(string bootstrapDirectory, int totalSteps, Action<string> log)
        {
            this.totalSteps = totalSteps;
            this.log = log;
            if (string.IsNullOrEmpty(bootstrapDirectory))
            {
                return;
            }

            this.stateFilePath = Path.Combine(bootstrapDirectory, "deploy-state.txt");
            try
            {
                // 回放上一份台账：给现场一个"上次断在哪"的显式结论，而不是让用户翻历史日志。
                if (File.Exists(this.stateFilePath))
                {
                    var previousLines = File.ReadAllLines(this.stateFilePath, Encoding.UTF8);
                    foreach (var line in previousLines)
                    {
                        if (line.StartsWith("RESULT", StringComparison.Ordinal))
                        {
                            log("[台账] 上次部署结论：" + line.Substring("RESULT".Length).TrimStart('\t'));
                        }
                    }

                    if (previousLines.Length > 0)
                    {
                        log("[台账] 上一份台账存于 " + this.stateFilePath + "（本次部署开始，已覆盖重写）。");
                    }
                }

                Directory.CreateDirectory(bootstrapDirectory);
                File.WriteAllText(this.stateFilePath, "STEP\tNO\tNAME\tSTATUS\tDURATION\tDETAIL" + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        /// <summary>记录步骤开始（running）：供现场在部署中实时查看当前停在哪一步。</summary>
        /// <param name="stepNo">步骤序号（1 起）。</param>
        /// <param name="stepName">步骤名。</param>
        public void RecordRunning(int stepNo, string stepName)
        {
            this.AppendLine(stepNo, stepName, "RUNNING", string.Empty, string.Empty);
        }

        /// <summary>记录步骤完成：耗时与进度同步写台账并回显部署日志。</summary>
        /// <param name="stepNo">步骤序号。</param>
        /// <param name="stepName">步骤名。</param>
        /// <param name="durationSeconds">耗时秒数（一位小数）。</param>
        public void RecordDone(int stepNo, string stepName, double durationSeconds)
        {
            this.AppendLine(stepNo, stepName, "DONE", durationSeconds.ToString("0.0"), string.Empty);
            AppendLogLine("步骤 " + stepNo + "/" + this.totalSteps + " 完成：" + stepName + "（" + durationSeconds.ToString("0.0") + " 秒）");
        }

        /// <summary>记录步骤跳过（如跳过 nginx / 干跑裁剪）：注明原因，避免"没跑"被误读为"漏了"。</summary>
        /// <param name="stepNo">步骤序号。</param>
        /// <param name="stepName">步骤名。</param>
        /// <param name="reason">跳过原因。</param>
        public void RecordSkipped(int stepNo, string stepName, string reason)
        {
            this.AppendLine(stepNo, stepName, "SKIPPED", string.Empty, reason ?? string.Empty);
            AppendLogLine("步骤 " + stepNo + "/" + this.totalSteps + " 跳过：" + stepName + "（" + reason + "）");
        }

        /// <summary>记录步骤失败：错误摘要截断到 200 字符写台账，并回显部署日志；随后由编排器抛出原异常。</summary>
        /// <param name="stepNo">步骤序号。</param>
        /// <param name="stepName">步骤名。</param>
        /// <param name="error">错误摘要。</param>
        public void RecordFailed(int stepNo, string stepName, string error)
        {
            var summary = TruncateOneLine(error);
            this.AppendLine(stepNo, stepName, "FAILED", string.Empty, summary);
            AppendLogLine("步骤 " + stepNo + "/" + this.totalSteps + " 失败：" + stepName + " —— " + summary);
        }

        /// <summary>记录部署最终结论（成功/失败+错误摘要）：下一次部署开始时回放给现场。</summary>
        /// <param name="succeeded">是否整体成功。</param>
        /// <param name="detail">结论摘要（失败时为根因链首行）。</param>
        public void RecordResult(bool succeeded, string detail)
        {
            if (this.stateFilePath == null)
            {
                return;
            }

            try
            {
                var line = "RESULT\t" + (succeeded ? "成功" : "失败") + "\t" + TruncateOneLine(detail);
                File.AppendAllText(this.stateFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        /// <summary>读取台账全文（安装器"部署台账"按钮展示用）：文件不存在返回 null。</summary>
        /// <returns>台账行清单；无台账返回 null。</returns>
        public List<string> ReadAllLines()
        {
            if (this.stateFilePath == null || !File.Exists(this.stateFilePath))
            {
                return null;
            }

            return new List<string>(File.ReadAllLines(this.stateFilePath, Encoding.UTF8));
        }

        /// <summary>台账文件完整路径（展示用）；未启用落盘返回 null。</summary>
        /// <returns>路径或 null。</returns>
        public string GetStateFilePath()
        {
            return this.stateFilePath;
        }

        /// <summary>追加一行台账：行式 Tab 分隔，含序号/名称/状态/耗时/明细；写失败静默。</summary>
        /// <param name="stepNo">步骤序号。</param>
        /// <param name="stepName">步骤名。</param>
        /// <param name="status">状态（RUNNING/DONE/SKIPPED/FAILED）。</param>
        /// <param name="duration">耗时文本。</param>
        /// <param name="detail">明细/错误摘要。</param>
        private void AppendLine(int stepNo, string stepName, string status, string duration, string detail)
        {
            if (this.stateFilePath == null)
            {
                return;
            }

            try
            {
                var line = "STEP\t" + stepNo + "\t" + stepName + "\t" + status + "\t" + duration + "\t"
                    + detail.Replace('\t', ' ');
                File.AppendAllText(this.stateFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        /// <summary>把错误文本收敛为单行并截断到 200 字符：台账与日志回显都保持一行可读。</summary>
        /// <param name="text">原始文本。</param>
        /// <returns>单行摘要。</returns>
        private static string TruncateOneLine(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            var oneLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return oneLine.Length > 200 ? oneLine.Substring(0, 200) + "…" : oneLine;
        }

        /// <summary>写一行台账回显到部署日志（带 [台账] 前缀）；回调缺失或异常时静默。</summary>
        /// <param name="text">文本。</param>
        private void AppendLogLine(string text)
        {
            if (this.log == null)
            {
                return;
            }

            try
            {
                this.log("[台账] " + text);
            }
            catch (Exception)
            {
            }
        }
    }
}
