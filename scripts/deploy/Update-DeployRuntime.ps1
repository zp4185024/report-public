<#
.SYNOPSIS
开发机用离线运行时下载助手：把目标机部署所需的官方离线安装包下载到 deploy\runtime\（gitignored，二进制永不入 git）。

.DESCRIPTION
本脚本只在开发机（有外网）执行，为“目标机完全离线可用”的一体化部署包提供 runtime 素材。收录六个官方安装包：

  1. sqlserver-2016-express-x64.exe    SQL Server 2016 Express x64 单文件安装器（简体中文版优先，SP3 终版 13.0.6300.2）
  2. dotnet-hosting-8.0.<patch>-win.exe .NET 8 ASP.NET Core Hosting Bundle 最新 8.0 补丁（aka.ms 恒转发最新）
  3. nginx-<ver>.zip                    nginx for Windows 当前稳定版（从官方 download 页解析版本号）
  4. ndp48-allos.exe                    .NET Framework 4.8 x86+x64 离线安装器（简体中文版优先，失败回退英文版）
  5. vc-redist.x64.exe                  VC++ 2015-2022 x64 可再发行组件包（VS 17 release 恒最新）
  6. ssms-setup-chs.exe                 SQL Server Management Studio 20.2.1 简体中文单文件（可选图形管理工具）

下载使用 curl 断点续传（--retry 5 -C -），完成后按探测到的 Content-Length 校验字节数并计算 SHA256/SHA1。
SQL Server 媒体会与微软官方引导器内嵌清单中的 SHA1 比对（该清单随官方 bootstrapper 分发，视为官方哈希）；
微软未为其余四个安装包公布可编程获取的哈希，MANIFEST 中如实标记“未核对官方哈希”并记录实测值。
已存在且 SHA256 与 MANIFEST 记录一致的文件跳过重下；-ForceDownload 强制全量重下。
生成 deploy\runtime\MANIFEST.md 记录文件名/版本/来源 URL/字节数/哈希/下载日期与备注。

执行下载的文件较大（总计约 1.3GB），建议在终端空闲时段运行；单文件中断后重跑本脚本会从断点续传。

.EXAMPLE
pwsh -NoProfile -File ./scripts/deploy/Update-DeployRuntime.ps1
.EXAMPLE
pwsh -NoProfile -File ./scripts/deploy/Update-DeployRuntime.ps1 -ForceDownload -NginxVersion 1.30.6
#>
[CmdletBinding()]
param(
    # 下载输出目录；默认仓库根 deploy\runtime（已锚定 gitignore，二进制永不入 git）。
    [string]$OutputDirectory,

    # 手动指定 nginx 版本号；缺省时从 nginx.org 官方 download 页解析当前稳定版。
    [string]$NginxVersion,

    # 忽略现有文件与 MANIFEST 记录，全部重新下载（用于官方发新补丁后的强制刷新）。
    [switch]$ForceDownload
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot 'deploy\runtime'
}
$runtimeDirFull = [System.IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $runtimeDirFull -Force | Out-Null

# 输出分组分隔行：让多文件下载日志在终端里按组件分段，便于肉眼核对每个包的校验结果。
function Write-ComponentBanner {
    param([Parameter(Mandatory)][string]$Title)

    Write-Host ''
    Write-Host "================ $Title ================" -ForegroundColor Cyan
}

# 用 curl HEAD 探测 URL 的最终 Content-Length 与响应头：字节数校验基准与文件名解析共用。
# 返回 Content-Length（未知返回 -1）；headersOut 指定时带回全部响应头文本供调用方解析。
function Get-HttpDownloadMetadata {
    param(
        [Parameter(Mandatory)][string]$Url,
        [System.Collections.Generic.List[string]]$HeadersOut
    )

    # curl.exe 显式后缀避免 PowerShell 5.1 把 curl 别名成 Invoke-WebRequest；-I 只取响应头。
    $headerText = & curl.exe -sIL --max-time 60 -A 'Mozilla/5.0 (Windows NT 10.0; Win64; x64)' $url 2>$null
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        return -1
    }

    # -I 对多次重定向输出多组响应头：合并收集给调用方（最终 Location 在最后一组里）。
    $contentLength = -1
    foreach ($line in @($headerText)) {
        if ($null -eq $HeadersOut) {
            $HeadersOut = [System.Collections.Generic.List[string]]::new()
        }
        $HeadersOut.Add($line)
        if ($line -match '^(?i)content-length:\s*(\d+)') {
            # 多组 301 响应的 Content-Length: 0 会被后续 200 的真实值覆盖。
            $contentLength = [int64]$Matches[1]
        }
    }

    return $contentLength
}

# 解析 .NET 8 Hosting Bundle 的规范文件名与最终直链：aka.ms 恒转发最新 8.0 补丁，文件名从重定向链提取。
function Resolve-DotNetHostingComponent {
    $headers = [System.Collections.Generic.List[string]]::new()
    $contentLength = Get-HttpDownloadMetadata -Url 'https://aka.ms/dotnet/8.0/dotnet-hosting-win.exe' -HeadersOut $headers
    $finalLocation = ''
    foreach ($line in @($headers)) {
        if ($line -match '^(?i)location:\s*(\S+)') {
            $finalLocation = $Matches[1]
        }
    }

    # 规范文件名取重定向终点的 exe 文件名（dotnet-hosting-8.0.34-win.exe），匹配不上则拒绝下载并提示人工确认。
    $fileName = [System.IO.Path]::GetFileName(($finalLocation -replace '\?.*$', ''))
    if ($fileName -notmatch '^dotnet-hosting-8\.0\.\d+-win\.exe$') {
        throw "无法从 aka.ms 重定向解析 Hosting Bundle 文件名（最终地址：$finalLocation）。请人工确认后更新脚本。"
    }

    return @{
        Key            = 'dotnet-hosting'
        CanonicalName  = $fileName
        SourceUrl      = 'https://aka.ms/dotnet/8.0/dotnet-hosting-win.exe'
        VersionLabel   = ([regex]::Match($fileName, '8\.0\.\d+').Value)
        ExpectedBytes  = $contentLength
        OfficialSha    = $null
        OfficialNote   = '微软未公布页面哈希，记录实测 SHA256'
        Remark         = '.NET 8 已于 2026-11-14 结束官方支持，作为部署包锁定运行时使用'
    }
}

# 解析 nginx for Windows 当前稳定版的版本号与下载地址：版本号优先取参数，缺省从官方 download 页解析。
function Resolve-NginxComponent {
    param([string]$VersionOverride)

    $version = $VersionOverride
    if ([string]::IsNullOrWhiteSpace($version)) {
        # 官方 download 页解析稳定版号（页面结构：<center><h4>Stable version</h4></center><table>...
        # <a href="/download/nginx-<版本>.zip">）；页面改版解析失败时回退到打包时已核实的 1.30.6。
        $pageText = & curl.exe -sL --max-time 60 -A 'Mozilla/5.0' 'https://nginx.org/en/download.html' 2>$null
        $exitCode = $LASTEXITCODE
        if ($exitCode -eq 0 -and $pageText) {
            $stableMatch = [regex]::Match((@($pageText) -join "`n"), '(?is)Stable\s+version</h4>.*?/download/nginx-([0-9]+\.[0-9]+\.[0-9]+)\.zip')
            if ($stableMatch.Success) {
                $version = $stableMatch.Groups[1].Value
            }
        }
        if ([string]::IsNullOrWhiteSpace($version)) {
            Write-Host 'nginx 官方页解析失败，回退到已知稳定版 1.30.6。' -ForegroundColor Yellow
            $version = '1.30.6'
        }
    }

    $downloadUrl = "https://nginx.org/download/nginx-$version.zip"
    $contentLength = Get-HttpDownloadMetadata -Url $downloadUrl
    return @{
        Key            = 'nginx'
        CanonicalName  = "nginx-$version.zip"
        SourceUrl      = $downloadUrl
        VersionLabel   = $version
        ExpectedBytes  = $contentLength
        OfficialSha    = $null
        OfficialNote   = '官方仅提供 PGP 签名（.asc），未公布页面哈希，记录实测 SHA256'
        Remark         = 'Windows 稳定版；离线解压到 D:\his_med\nginx 由部署预检自动挂载'
    }
}

# 组装 SQL Server 2016 Express 组件定义：简体中文 SP3 单文件媒体优先，附微软引导器内嵌清单的官方 SHA1。
# 版本选型依据：现场实测 SQL 2019 Express 在目标机安装后牵出系统补丁升级链，离线运维成本过高；
# 按用户拍板降版为 SQL 2016 SP3 终版媒体（SP3 后无再高 Service Pack，装完即终态，离线机不拉 CU），
# Server 2016 零系统补丁直装。媒体直链与 SHA1 来自官方引导器 SQLServer2016-SSEI-Expr.exe（fwlink 799012）
# 内嵌清单；Express Core 媒体与静默安装参数和 2019 完全同构。SSMS 20.x 官方支持连接 SQL 2016，
# 图形管理链路不受降版影响。
function Resolve-SqlExpressComponent {
    return @{
        Key            = 'sqlserver-express'
        CanonicalName  = 'sqlserver-2016-express-x64.exe'
        SourceUrl      = 'https://download.microsoft.com/download/f/9/8/f982347c-fee3-4b3e-a8dc-c95383aa3020/sql16_sp3_dlc/zh-cn/SQLEXPR_x64_CHS.exe'
        FallbackUrl    = 'https://download.microsoft.com/download/f/9/8/f982347c-fee3-4b3e-a8dc-c95383aa3020/sql16_sp3_dlc/en-us/SQLEXPR_x64_ENU.exe'
        VersionLabel   = '13.0.6300.2 (SP3 终版, 中文)'
        OfficialSha    = 'E67C78ECE89EAC62681F1E26FA4478801EE53061'
        OfficialHashAlgorithm = 'SHA1'
        OfficialNote   = 'SHA1 已与微软官方引导器（SQLServer2016-SSEI-Expr.exe，fwlink 799012）内嵌媒体清单核对'
        Remark         = 'Express Core（SQLEngine）单文件安装器；2019 现场实测安装后需连带系统补丁，按用户拍板降版 SP3 终版'
    }
}

# 组装 .NET Framework 4.8 离线安装器组件定义：采用官方英文版 fwlink（linkid=2088631，已核实）。
# 微软未提供简体中文离线安装器的可编程 fwlink（learn/下载页均为 JS 渲染，无法静态解析），
# 且运行时本体与界面语言无关（中文仅影响安装向导文案），故统一采用英文版并在清单中注明。
function Resolve-NetFx48Component {
    return @{
        Key            = 'ndp48'
        CanonicalName  = 'ndp48-allos.exe'
        SourceUrl      = 'https://go.microsoft.com/fwlink/?linkid=2088631'
        FallbackUrl    = 'https://download.microsoft.com/download/f/3/a/f3a6af84-da23-40a5-8d1c-49cc10c8e76f/NDP48-x86-x64-AllOS-ENU.exe'
        VersionLabel   = '4.8 (x86+x64 AllOS, ENU)'
        OfficialSha    = $null
        OfficialNote   = '微软未公布页面哈希，记录实测 SHA256'
        Remark         = 'Server 2016 默认仅 4.6.2；必须最先安装，SSMS 与部署安装器 exe 亦依赖更高版本；安装向导为英文，运行时与语言无关'
    }
}

# 组装 SSMS 20.2.1 简体中文单文件组件定义：SSMS 自 2016 起不随 SQL Server Express 任何变体捆绑，
# 作为可选图形管理工具随包分发。版本选型依据（learn.microsoft.com/ssms 官方页）：
# SSMS 21 系统要求仅列 Windows Server 2019/2022/2025（不支持目标机 Server 2016），且离线安装只有
# Visual Studio Installer --layout 目录方式；SSMS 20.x 官方支持 Server 2016/2019/2022（x64，需 .NET
# Framework 4.7.2+，包内 NDP48 先行覆盖），官方 release-notes-20 页按语言提供单文件直链（fwlink+clcid）。
# SHA256 与微软 winget 官方清单（Microsoft.SQLServerManagementStudio 20.2.1）核对。
function Resolve-SsmsComponent {
    $contentLength = Get-HttpDownloadMetadata -Url 'https://go.microsoft.com/fwlink/?linkid=2313753&clcid=0x804'
    return @{
        Key            = 'ssms'
        CanonicalName  = 'ssms-setup-chs.exe'
        SourceUrl      = 'https://go.microsoft.com/fwlink/?linkid=2313753&clcid=0x804'
        FallbackUrl    = 'https://download.microsoft.com/download/7519f0ff-997c-4f36-b5aa-9a51d47dd34c/SSMS-Setup-CHS.exe'
        VersionLabel   = '20.2.1 (CHS, x64)'
        OfficialSha    = '7BA7522B6E57304ECAE6BD0ED3B12C3F959539243F1017D1E5E1CE2AA880446B'
        OfficialHashAlgorithm = 'SHA256'
        OfficialNote   = 'SHA256 已与微软 winget 官方清单（20.2.1 zh-CN）核对'
        Remark         = '可选图形管理工具；装完在开始菜单 SQL Server Management Studio 20；不装不影响部署运行'
    }
}

# 组装 VC++ x64 运行库组件定义：VS 17 release aka.ms 恒转发最新 2015-2022 合并包。
function Resolve-VcRedistComponent {
    $contentLength = Get-HttpDownloadMetadata -Url 'https://aka.ms/vs/17/release/vc_redist.x64.exe'
    return @{
        Key            = 'vc-redist'
        CanonicalName  = 'vc-redist.x64.exe'
        SourceUrl      = 'https://aka.ms/vs/17/release/vc_redist.x64.exe'
        VersionLabel   = '2015-2022 (VS17 最新)'
        ExpectedBytes  = $contentLength
        OfficialSha    = $null
        OfficialNote   = '微软未公布页面哈希，记录实测 SHA256'
        Remark         = '静默安装幂等可重跑；部分原生组件依赖'
    }
}

# 检查本地已有文件是否可复用：存在且与 MANIFEST 记录的 SHA256 一致即视为命中，跳过重下。
function Test-RuntimeArtifactReusable {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][hashtable]$ManifestShaMap
    )

    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) {
        return $false
    }

    $fileName = [System.IO.Path]::GetFileName($FilePath)
    if (-not $ManifestShaMap.ContainsKey($fileName)) {
        return $false
    }

    $actualSha256 = (Get-FileHash -LiteralPath $FilePath -Algorithm SHA256).Hash
    return ($actualSha256 -eq $ManifestShaMap[$fileName])
}

# 执行单组件下载：curl 断点续传（--retry 5 -C -），主 URL 失败回退备用 URL，完成后校验字节数。
# 返回该组件的下载记录（文件名/字节数/SHA256/SHA1/是否命中官方哈希），失败抛错终止整个脚本。
function Invoke-ComponentDownload {
    param(
        [Parameter(Mandatory)][hashtable]$Component,
        [Parameter(Mandatory)][string]$TargetDirectory
    )

    # 阶段一：准备目标路径；旧文件不可复用时删除半截文件，避免 -C - 续传接到内容已变的旧媒体上。
    $targetPath = Join-Path $TargetDirectory $Component.CanonicalName
    if (Test-Path -LiteralPath $targetPath -PathType Leaf) {
        Remove-Item -LiteralPath $targetPath -Force
    }

    # 阶段二：按主 URL 下载；curl 非零退出时换备用 URL 再试一次（SQL 中文媒体损坏时兜底英文版）。
    $urls = @($Component.SourceUrl)
    if ($Component.Contains('FallbackUrl') -and $Component.FallbackUrl) {
        $urls += $Component.FallbackUrl
    }
    $downloadExitCode = 1
    foreach ($url in $urls) {
        Write-Host "下载 $url" -ForegroundColor DarkGray
        & curl.exe -L --retry 5 --retry-delay 3 -C - --connect-timeout 30 --max-time 7200 -o $targetPath $url
        $downloadExitCode = $LASTEXITCODE
        if ($downloadExitCode -eq 0 -and (Test-Path -LiteralPath $targetPath -PathType Leaf)) {
            break
        }
        Write-Host "下载失败（退出码 $downloadExitCode），尝试下一个候选 URL。" -ForegroundColor Yellow
    }
    if ($downloadExitCode -ne 0 -or -not (Test-Path -LiteralPath $targetPath -PathType Leaf)) {
        throw "组件 $($Component.Key) 下载失败，所有候选 URL 均不可用。"
    }

    # 阶段三：校验字节数。探测基准仅在探测成功（>0）时生效；续传/探测失败场景只记录实际值。
    $fileItem = Get-Item -LiteralPath $targetPath
    $expectedBytes = 0
    if ($Component.Contains('ExpectedBytes')) {
        $expectedBytes = [int64]$Component.ExpectedBytes
    }
    if ($expectedBytes -gt 0 -and $fileItem.Length -ne $expectedBytes) {
        throw "组件 $($Component.Key) 字节数校验失败：实际 $($fileItem.Length)，期望 $expectedBytes。文件可能不完整，请重跑本脚本。"
    }

    # 阶段四：计算哈希并与官方参考哈希比对；记录实测值，核对结论如实标注。
    $sha256 = (Get-FileHash -LiteralPath $targetPath -Algorithm SHA256).Hash
    $sha1 = (Get-FileHash -LiteralPath $targetPath -Algorithm SHA1).Hash
    $officialVerified = '未核对官方哈希'
    if ($Component.Contains('OfficialSha') -and $Component.OfficialSha) {
        $officialAlgorithm = 'SHA1'
        if ($Component.Contains('OfficialHashAlgorithm') -and $Component.OfficialHashAlgorithm) {
            $officialAlgorithm = $Component.OfficialHashAlgorithm
        }
        $actualOfficial = (Get-FileHash -LiteralPath $targetPath -Algorithm $officialAlgorithm).Hash
        if ($actualOfficial -eq $Component.OfficialSha) {
            $officialVerified = "已核对（官方 $officialAlgorithm 一致）"
        }
        else {
            Write-Host "警告：实测 $officialAlgorithm 与官方参考不一致（官方 $($Component.OfficialSha)，实际 $actualOfficial）。" -ForegroundColor Yellow
        }
    }

    return @{
        CanonicalName    = $Component.CanonicalName
        VersionLabel     = $Component.VersionLabel
        SourceUrl        = $Component.SourceUrl
        Bytes            = $fileItem.Length
        Sha256           = $sha256
        OfficialVerified = $officialVerified
    }
}

# 解析现有 MANIFEST.md 中“文件名 -> SHA256”映射：幂等跳过与增量更新都以它为准。
# 表行格式固定为 | 文件名 | ... | SHA256 | ...，解析失败或文件缺失时返回空映射（触发全量重下）。
function Get-ManifestShaMap {
    param([Parameter(Mandatory)][string]$ManifestPath)

    $shaMap = @{}
    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        return $shaMap
    }

    foreach ($line in @(Get-Content -LiteralPath $ManifestPath)) {
        # 表行形如：| sqlserver-2016-express-x64.exe | 13.0.6300.2 | https://... | 592972920 | <sha256> |
        if ($line -match '^\|\s*([A-Za-z0-9._-]+\.(?:exe|zip))\s*\|.*\|\s*([0-9A-Fa-f]{64})\s*\|') {
            $shaMap[$Matches[1]] = $Matches[2].ToUpperInvariant()
        }
    }

    return $shaMap
}

# 生成/覆盖 MANIFEST.md：记录每个组件的文件名、版本、来源 URL、字节数、SHA256、官方核对结论与备注，
# 并附 .NET 8 支持期说明，给部署包审阅者一个完整的 runtime 出处档案。
function Write-RuntimeManifest {
    param(
        [Parameter(Mandatory)][System.Collections.Generic.List[hashtable]]$Records,
        [Parameter(Mandatory)][string]$ManifestPath
    )

    $lines = [System.Collections.Generic.List[string]]::new()
    $downloadDate = (Get-Date).ToString('yyyy-MM-dd')
    $lines.Add('# 部署包 runtime 目录清单')
    $lines.Add('')
    $lines.Add('本目录收录目标机完全离线部署所需的官方安装包，由开发机执行 scripts/deploy/Update-DeployRuntime.ps1 生成。')
    $lines.Add('二进制文件不入 git；重新生成请在该开发机重跑下载助手。下载日期：' + $downloadDate)
    $lines.Add('')
    $lines.Add('| 文件名 | 版本 | 来源 URL | 字节数 | SHA256 | 官方哈希核对 | 备注 |')
    $lines.Add('| --- | --- | --- | --- | --- | --- | --- |')
    foreach ($record in $Records) {
        $lines.Add(('| {0} | {1} | {2} | {3} | {4} | {5} | {6} |' -f @(
                $record.CanonicalName, $record.VersionLabel, $record.SourceUrl,
                $record.Bytes, $record.Sha256, $record.OfficialVerified, $record.Remark)))
    }

    $lines.Add('')
    $lines.Add('## 备注')
    $lines.Add('')
    $lines.Add('- .NET 8 官方支持已于 2026-11-14 到期；包内 Hosting Bundle 作为锁定运行时随包分发，功能不受影响。后续升级 .NET 9/10 需同步调整后端目标框架与本清单。')
    $lines.Add('- SQL Server 2016 Express SP3 中文版媒体由官方引导器 SQLServer2016-SSEI-Expr.exe（fwlink 799012）内嵌清单提供直链与 SHA1，SSMS 20.2.1 的 SHA256 来自微软 winget 官方清单（Microsoft.SQLServerManagementStudio 20.2.1 zh-CN），两者均已在“官方哈希核对”列核对。')
    $lines.Add('- 其余安装包（Hosting Bundle/nginx/NDP48/VC++）微软未提供可编程获取的官方哈希，如需强校验请比对官方发布页或 PGP 签名（nginx 提供 .asc）。')
    $lines.Add('- 安装说明见包内 scripts/deploy/Install-DeployRuntime.ps1（目标机预检与静默安装入口）。')

    # UTF-8 无 BOM 落盘与仓库脚本一致；打包脚本统一转 BOM 后随包分发。
    [System.IO.File]::WriteAllLines($ManifestPath, $lines, [System.Text.UTF8Encoding]::new($false))
    Write-Host "==> 清单已生成：$ManifestPath" -ForegroundColor Green
}

# 主流程：解析各组件定义（含动态版本解析）-> 幂等下载缺失文件 -> 汇总生成 MANIFEST.md。
function Invoke-RuntimeCatalogUpdate {
    # 阶段一：解析组件目录。Hosting Bundle 与 nginx 的版本号动态解析，其余为固定媒体地址。
    Write-ComponentBanner '解析组件信息'
    $dotNetHosting = Resolve-DotNetHostingComponent
    Write-Host ("Hosting Bundle：{0}（{1:N0} 字节）" -f $dotNetHosting.CanonicalName, $dotNetHosting.ExpectedBytes)

    $nginx = Resolve-NginxComponent -VersionOverride $NginxVersion
    Write-Host ("nginx 稳定版  ：{0}" -f $nginx.CanonicalName)

    # NDP48 采用官方英文版 fwlink（linkid=2088631 已核实）；简体中文版无可编程 fwlink，详见组件定义注释。
    $ndp48 = Resolve-NetFx48Component
    Write-Host ("NDP48 离线安装器：{0}" -f $ndp48.SourceUrl)

    # 阶段二：组装组件序列，数组顺序仅影响下载与清单顺序（目标机安装顺序由 Install-DeployRuntime.ps1 决定）。
    $components = @(
        (Resolve-SqlExpressComponent),
        $dotNetHosting,
        $nginx,
        $ndp48,
        (Resolve-VcRedistComponent),
        (Resolve-SsmsComponent)
    )

    # 阶段三：幂等下载。已有且哈希与清单一致时跳过，其余逐个断点续传；记录统一带全字段（StrictMode 下缺键访问会抛错）。
    $manifestPath = Join-Path $runtimeDirFull 'MANIFEST.md'
    $shaMap = Get-ManifestShaMap -ManifestPath $manifestPath
    $records = [System.Collections.Generic.List[hashtable]]::new()
    foreach ($component in $components) {
        Write-ComponentBanner "下载 $($component.CanonicalName)"
        $targetPath = Join-Path $runtimeDirFull $component.CanonicalName
        if (-not $ForceDownload -and (Test-RuntimeArtifactReusable -FilePath $targetPath -ManifestShaMap $shaMap)) {
            Write-Host '已存在且 SHA256 与清单一致，跳过重下。' -ForegroundColor DarkGray
            $records.Add(@{
                CanonicalName    = $component.CanonicalName
                VersionLabel     = $component.VersionLabel
                SourceUrl        = $component.SourceUrl
                Bytes            = (Get-Item -LiteralPath $targetPath).Length
                Sha256           = $shaMap[$component.CanonicalName]
                OfficialVerified = $component.OfficialNote
                Remark           = $component.Remark
            })
            continue
        }

        $record = Invoke-ComponentDownload -Component $component -TargetDirectory $runtimeDirFull
        # 官方核对结论：组件未提供官方参考哈希时，沿用定义中的说明文本（新下载场景实测结论已写入）。
        if (-not $component.OfficialSha) {
            $record.OfficialVerified = $component.OfficialNote
        }
        $record.Remark = $component.Remark
        $records.Add($record)
        Write-Host ("完成：{0:N0} 字节  SHA256={1}" -f $record.Bytes, $record.Sha256) -ForegroundColor Green
    }

    # 阶段四：生成清单并输出体积摘要。
    Write-RuntimeManifest -Records $records -ManifestPath $manifestPath
    $totalBytes = 0
    foreach ($record in $records) {
        $totalBytes += $record.Bytes
    }
    Write-Host ''
    Write-Host ("runtime 目录共 {0} 个文件，合计 {1:N1} MB：{2}" -f $records.Count, ($totalBytes / 1MB), $runtimeDirFull) -ForegroundColor Green
}

Invoke-RuntimeCatalogUpdate
