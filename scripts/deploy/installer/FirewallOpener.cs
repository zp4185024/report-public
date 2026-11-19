// <copyright file="FirewallOpener.cs" company="hd-report-center">
// 防火墙放行：netsh 原生进程按固定规则名先删后加实现幂等，替代部署脚本中的同名 netsh 调用。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;

    /// <summary>
    /// Windows 防火墙入站规则编排：nginx 前端端口与 IIS 后端端口各一条 TCP 入站规则，
    /// 规则名带端口保证不同端口的重复部署互不干扰；delete 对不存在的规则安全无副作用。
    /// </summary>
    public static class FirewallOpener
    {
        /// <summary>
        /// 放行 nginx 前端端口与后端端口：每条规则先删后加（幂等），add 退出码非 0 视为失败抛错，
        /// 与部署脚本 Set-DeployFirewallRules 的判定方式一致。
        /// </summary>
        /// <param name="nginxPort">nginx 前端监听端口。</param>
        /// <param name="backendPort">IIS 后端端口。</param>
        /// <param name="log">部署日志回调。</param>
        public static void OpenPorts(int nginxPort, int backendPort, Action<string> log)
        {
            // 规则定义与部署脚本完全一致：名字含产品关键字与端口，重复部署按端口替换而非叠加。
            var keyword = ProductProfile.Current.DeployKeyword;
            var rules = new[]
            {
                new { Name = keyword + "-nginx-" + nginxPort, Port = nginxPort },
                new { Name = keyword + "-backend-" + backendPort, Port = backendPort }
            };

            foreach (var rule in rules)
            {
                // 先删后加：delete 输出与退出码忽略（规则不存在也属正常路径），add 才判定成败。
                ProcessRunner.Run(
                    "netsh.exe",
                    "advfirewall firewall delete rule name=\"" + rule.Name + "\"",
                    null,
                    null);
                var addResult = ProcessRunner.Run(
                    "netsh.exe",
                    "advfirewall firewall add rule name=\"" + rule.Name + "\" dir=in action=allow protocol=TCP localport=" + rule.Port,
                    null,
                    null);
                if (!addResult.ExitCode.HasValue || addResult.ExitCode.Value != 0)
                {
                    throw new InvalidOperationException(
                        "防火墙放行端口 " + rule.Port + " 失败，退出码 " + (addResult.ExitCode.HasValue ? addResult.ExitCode.Value.ToString() : "未启动") + "。");
                }

                log("==> 防火墙已放行 TCP " + rule.Port + "（" + rule.Name + "）");
            }
        }

        /// <summary>
        /// 干跑预览：只打印将要放行的端口清单，不做任何系统变更，与 WhatIf 计划分支文案对齐。
        /// </summary>
        /// <param name="nginxPort">nginx 前端监听端口。</param>
        /// <param name="backendPort">IIS 后端端口。</param>
        /// <param name="log">部署日志回调。</param>
        public static void PreviewOpenPorts(int nginxPort, int backendPort, Action<string> log)
        {
            log("[干跑预览] 将放行防火墙入站 TCP 端口：" + nginxPort + "、" + backendPort);
        }
    }
}
