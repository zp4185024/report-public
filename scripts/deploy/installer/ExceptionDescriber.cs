// <copyright file="ExceptionDescriber.cs" company="hd-report-center">
// 异常根因描述器：沿 InnerException 链钻到最内层，逐层拼出“类型名：消息”的完整根因链文本，
// 供 IIS/MWA 相关日志与失败提示使用，杜绝 TypeInitializationException 之类外壳异常掩盖真实错误。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Text;

    /// <summary>
    /// 异常根因描述器：安装器现场日志面向运维人员，外壳异常（如 TypeInitializationException）的自身消息
    /// 只说“初始化失败”不说为什么；本工具把整条 InnerException 链逐层展开成多行文本，
    /// 第一行即最内层根因，配合只读账号/超时/行数上限等现场约束快速定位真实失败点。
    /// </summary>
    public static class ExceptionDescriber
    {
        /// <summary>
        /// 沿 InnerException 链钻取并逐层拼接“类型名：消息”：从最内层（根因）到最外层依次排列，
        /// 层与层之间用 Environment.NewLine 分隔；异常链上的循环引用只记录首次出现的异常，
        /// 输入为 null 时安全降级为“未知错误”。
        /// </summary>
        /// <param name="exception">待描述的异常，可为 null。</param>
        /// <returns>多行根因链文本（每行“命名空间.类型名：消息”）；输入为 null 时返回“未知错误”。</returns>
        public static string DescribeException(Exception exception)
        {
            if (exception == null)
            {
                return "未知错误";
            }

            // 阶段一：沿 InnerException 钻到最内层；visited 集合防御个别互操作异常的循环引用链，避免死循环。
            var chain = new List<Exception>();
            var visited = new HashSet<Exception>();
            var current = exception;
            while (current != null && visited.Add(current))
            {
                chain.Add(current);
                current = current.InnerException;
            }

            // 阶段二：从最内层（根因）向外逐层拼接，保证运维读到的第一行就是真正的失败原因而不是外壳。
            var builder = new StringBuilder();
            for (var index = chain.Count - 1; index >= 0; index--)
            {
                if (builder.Length > 0)
                {
                    builder.Append(Environment.NewLine);
                }

                builder.Append(chain[index].GetType().FullName).Append("：").Append(chain[index].Message);
            }

            return builder.ToString();
        }
    }
}
