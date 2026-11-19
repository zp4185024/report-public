// <copyright file="EnvironmentCheck.cs" company="hd-report-center">
// 环境检测共享符号与统计：安装器各子系统输出统一的对错标记与警告计数容器。
// </copyright>
namespace HdReportCenter.Setup
{
    /// <summary>
    /// 检测日志符号：与安装器历史日志保持同一视觉语言（通过/阻断/警告），供表单与各子系统共同引用。
    /// </summary>
    public static class CheckSymbols
    {
        /// <summary>检测日志“通过”标记。</summary>
        public const string Pass = "✓";

        /// <summary>检测日志“阻断”标记。</summary>
        public const string Blocking = "✗";

        /// <summary>检测日志“警告”标记。</summary>
        public const string Warning = "⚠";
    }

    /// <summary>
    /// 一次环境检测的统计结果：按警告级累计计数（阻断级仅包目录完整性检测，以独立布尔结论表达），
    /// 用于状态栏一句话结论。
    /// </summary>
    public sealed class CheckStatistics
    {
        /// <summary>警告项数量：不阻断部署，只写日志并汇入状态栏结论。</summary>
        public int Warning;
    }
}
