// <copyright file="HlyyDeployStaging.cs" company="hd-report-center">
// 前后端落位器：独立部署目录启用时把包内 backend/frontend 整目录复制到部署目录（幂等），包目录保持
// 交付原态——语义与 v3 旧 Setup 的 ResolveBackendRoot/EnsureFrontendDeployed 一致：
// backend 以"目标已含 appsettings.json=同一安装流程前序步骤已落位"判幂等续用，真正的残留防护由
// 配置层"已存在不覆盖"承担（v3 实锤教训：残留拒绝只能放配置层不能放复制层）；
// frontend 以"目标已含 index.html"判幂等跳过。
// </copyright>
namespace HdReportCenter.Setup
{
    using System;
    using System.IO;

    /// <summary>
    /// 前后端落位：仅独立部署目录启用时有实际动作；同域运行时零动作返回（安装器不复制任何文件）。
    /// 落位完成后运行配置/IIS 站点/nginx root 全部经 DeploymentOptions 指向部署目录。
    /// </summary>
    public static class HlyyDeployStaging
    {
        /// <summary>
        /// 幂等落位 backend/frontend 到部署目录：backend 目标已含 appsettings.json 视为已落位直接续用；
        /// frontend 目标已含 index.html 视为已落位跳过；其余情况整目录复制（600MB 级，日志即时回显进度）。
        /// </summary>
        /// <param name="options">部署参数（包根与部署目录）。</param>
        /// <param name="log">部署日志回调。</param>
        public static void Materialize(DeploymentOptions options, Action<string> log)
        {
            if (!options.HasSeparateDeployRoot)
            {
                log("部署目录未启用（与包目录同域）：包内运行，无落位动作。");
                return;
            }

            var packageRoot = Path.GetFullPath(options.PackageRoot).TrimEnd('\\');
            var deployRoot = Path.GetFullPath((options.DeployRoot ?? string.Empty).Trim()).TrimEnd('\\');

            // 阶段一：backend 落位——目标已有 appsettings.json 视为同一安装流程前序步骤已复制，直接续用；
            // 真正的残留/重装防护由配置层"已存在不覆盖"检查承担（v3 实锤：残留拒绝不能放复制层）。
            var backendSource = Path.Combine(packageRoot, ProductProfile.Current.BackendRelativePath);
            var backendTarget = Path.Combine(deployRoot, "backend");
            if (!Directory.Exists(backendSource))
            {
                throw new InvalidOperationException("部署包内缺少 backend 目录：" + backendSource + "；请完整解压交付包后再安装。");
            }

            if (File.Exists(Path.Combine(backendTarget, "appsettings.json")))
            {
                log("部署目录 backend 已含 appsettings.json（前序步骤已落位），直接续用：" + backendTarget);
            }
            else
            {
                log("部署目录与包目录分离：复制 backend 到 " + backendTarget + "（约600MB，请稍候）…");
                CopyDirectory(backendSource, backendTarget);
                log("backend复制完成（部署目录独立于包目录，包目录保持交付原态）。");
            }

            // 阶段二：frontend 落位——目标已有 index.html 视为已落位，幂等跳过。
            var frontendSource = Path.Combine(packageRoot, ProductProfile.Current.FrontendRelativePath);
            var frontendTarget = Path.Combine(deployRoot, "frontend");
            if (!Directory.Exists(frontendSource))
            {
                log("包内缺少 frontend 目录，跳过前端落位。");
                return;
            }

            if (File.Exists(Path.Combine(frontendTarget, "index.html")))
            {
                log("部署目录 frontend 已落位（index.html 存在），幂等跳过：" + frontendTarget);
                return;
            }

            log("复制 frontend 到 " + frontendTarget + " …");
            CopyDirectory(frontendSource, frontendTarget);
            log("frontend复制完成。");
        }

        /// <summary>递归复制目录（含全部子目录与文件，覆盖已存在同名文件）。</summary>
        /// <param name="source">源目录。</param>
        /// <param name="target">目标目录。</param>
        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            // string.Replace(string,string) 恒为 Ordinal 比较；GetDirectories/GetFiles 返回路径
            // 以 source 原文为前缀，直接前缀替换即得目标路径（net48 无 StringComparison 重载）。
            foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(directory.Replace(source, target));
            }

            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                File.Copy(file, file.Replace(source, target), true);
            }
        }
    }
}
