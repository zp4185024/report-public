// <copyright file="ProcessRunner.cs" company="hd-report-center">
// 原生进程执行器：统一封装 netsh/nginx/dotnet 等原生 exe 调用，带日志回显与退出码语义，全程不触碰 PowerShell。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Text;
    using System.Threading;

    /// <summary>
    /// 原生 exe 执行结果：退出码与两路标准输出，供调用方判定成败并把输出写入部署日志。
    /// </summary>
    public sealed class ProcessResult
    {
        /// <summary>进程退出码；进程未能启动时为 null。</summary>
        public int? ExitCode;

        /// <summary>标准输出按行拆分后的全部内容。</summary>
        public List<string> StandardOutput = new List<string>();

        /// <summary>标准错误按行拆分后的全部内容。</summary>
        public List<string> StandardError = new List<string>();
    }

    /// <summary>
    /// 原生进程统一入口：所有外部命令都经此处启动并记录命令行与退出码，保证服务器上排障时
    /// 日志能看到“执行了什么命令、参数是什么、退出码是多少”。绝不调用 powershell.exe。
    /// </summary>
    public static class ProcessRunner
    {
        /// <summary>
        /// 同步执行一个原生 exe 并收集输出：输出量小的命令（netsh、nginx -t、dotnet --list-runtimes）
        /// 用先读两路流再等退出的顺序避免管道死锁；启动失败按空结果处理并记录异常。
        /// 输出编码默认 UTF-8（netsh/nginx/dotnet），console 类工具（appcmd）可传 OEM 码页避免中文乱码。
        /// </summary>
        /// <param name="fileName">可执行文件名或完整路径；裸名走 PATH 解析。</param>
        /// <param name="arguments">命令行参数字符串。</param>
        /// <param name="workingDirectory">工作目录；null 时继承当前目录。</param>
        /// <param name="log">日志回调；可为 null。</param>
        /// <param name="timeoutMilliseconds">等待退出的毫秒数上限。</param>
        /// <param name="outputEncoding">两路输出的解码编码；null 时按 UTF-8。</param>
        /// <returns>执行结果；进程未能启动时退出码为 null。</returns>
        public static ProcessResult Run(
            string fileName,
            string arguments,
            string workingDirectory,
            Action<string> log,
            int timeoutMilliseconds = 30000,
            Encoding outputEncoding = null)
        {
            // 阶段一：记录即将执行的原生命令与工作目录，保证服务器现场可按日志复现。
            if (log != null)
            {
                log("[执行] " + fileName + " " + arguments + (workingDirectory == null ? string.Empty : "（工作目录 " + workingDirectory + "）"));
            }

            var selectedEncoding = outputEncoding ?? Encoding.UTF8;
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = selectedEncoding,
                StandardErrorEncoding = selectedEncoding
            };
            if (workingDirectory != null)
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            // 阶段二：启动并按“先排空两路流、再等退出”的顺序收集输出，输出量大时不会撑爆管道缓冲。
            var result = new ProcessResult();
            try
            {
                using (var process = Process.Start(startInfo))
                {
                    var stdoutTask = process.StandardOutput.ReadToEndAsync();
                    var stderrTask = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(timeoutMilliseconds))
                    {
                        // 超时强杀：让调用方拿到非零结论，避免现场卡死在无响应的外部命令上。
                        try
                        {
                            process.Kill();
                        }
                        catch (InvalidOperationException)
                        {
                        }

                        process.WaitForExit(5000);
                        if (log != null)
                        {
                            log("[超时] 命令超过 " + timeoutMilliseconds + " 毫秒未退出，已强制结束。");
                        }
                    }

                    result.StandardOutput = SplitLines(stdoutTask.Result);
                    result.StandardError = SplitLines(stderrTask.Result);
                    result.ExitCode = process.ExitCode;
                    if (log != null)
                    {
                        log("[退出码] " + result.ExitCode.Value);
                    }
                }
            }
            catch (Exception ex)
            {
                // 启动失败（如 PATH 无 dotnet、nginx.exe 缺失）：返回空结果，由调用方按失败分支给出业务提示。
                if (log != null)
                {
                    log("[失败] 无法启动命令：" + ex.Message);
                }

                result.ExitCode = null;
            }

            return result;
        }

        /// <summary>
        /// 把一段标准输出文本按换行拆分为行清单：兼容 CRLF/LF/CR，剔除末尾空行，空文本返回空清单。
        /// </summary>
        /// <param name="text">原始输出文本，可为 null。</param>
        /// <returns>非空行清单。</returns>
        public static List<string> SplitLines(string text)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(text))
            {
                return lines;
            }

            // 统一先按 CR 规整再按 LF 拆分：netsh/nginx 在不同代码页与管道形态下输出的换行风格不固定。
            var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            var parts = normalized.Split('\n');
            for (var index = 0; index < parts.Length; index++)
            {
                // 末尾因换行符产生的空串丢弃，中间的空行保留（nginx -t 输出偶有空行，保留可读性）。
                if (index == parts.Length - 1 && parts[index].Length == 0)
                {
                    continue;
                }

                lines.Add(parts[index]);
            }

            return lines;
        }

        /// <summary>
        /// 等待一段极短时间：轮询场景（TCP 探活、建表轮询）统一的间隔原语，替代线程内忙等。
        /// </summary>
        /// <param name="milliseconds">等待毫秒数。</param>
        public static void Sleep(int milliseconds)
        {
            Thread.Sleep(milliseconds);
        }
    }
}
