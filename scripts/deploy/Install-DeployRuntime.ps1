<#
.SYNOPSIS
目标机离线运行时预检与静默安装器：逐项检测部署所需环境组件，缺失时从部署包内 runtime\ 目录静默安装。全程零外网依赖。

.DESCRIPTION
本脚本随部署包分发（scripts\deploy\Install-DeployRuntime.ps1），在目标服务器上以管理员身份执行，
按以下顺序“检测→缺则装”五个组件，全程幂等（重复执行已装项自动跳过）：

  a. .NET Framework 4.8     注册表 Release < 528040 时静默安装（ndp48-allos.exe /quiet /norestart）；
                            装完提示建议重启后重跑本脚本再继续部署。
  b. VC++ 2015-2022 x64     直接静默安装（/install /quiet /norestart），重复安装无害。
  c. .NET 8 Hosting Bundle  dotnet --list-runtimes 无 Microsoft.AspNetCore.App 8.* 时静默安装；
                            装完提示需 iisreset 让 IIS 加载 ASP.NET Core Module V2。
  d. SSMS 20.2.1 (CHS)      可选图形管理工具：卸载注册表键无 SSMS 时静默安装（/install /quiet /norestart）；
                            等待至多 30 分钟，退出码 3010 视为成功需重启；-SkipSsms 可整体跳过该环节。
  e. SQL Server 2016 Express 双保险检测已有实例（服务名 + 注册表 InstalledInstances）；机器上无任何
                            实例才静默安装默认实例 MSSQLSERVER，SA 密码取环境变量 HD_REPORT_CENTER_DB_PASSWORD，
                            安装前做强密码策略预检（长度 + 至少三类字符）；等待至多 30 分钟，
                            退出码 3010 视为成功需重启，失败输出 setup Summary.txt 尾部辅助排障。
  f. nginx for Windows      按 start-deploy.ps1 同款检测逻辑找不到现网 nginx 且包内带 nginx zip 时，
                            解压到 -NginxInstallRoot（默认 D:\his_med\nginx，已存在则不动），并把该目录
                            作为后续部署的 NginxPrefix 默认值返回。

每个组件输出一条状态行（已安装 / 本次安装 / 跳过 + 原因），主入口返回结果对象供调用方（start-deploy.ps1
预检阶段）取用 NginxPrefix。检测类纯函数（Get-DotNetFrameworkRelease、Test-DotNet8AspNetRuntime、
Test-SqlServerInstancePresent 等）支持桩输入参数，可被点源后单独调用做回归测试。
执行前置要求：管理员权限；PowerShell 5.1+；包内 runtime\ 目录由开发机 Update-DeployRuntime.ps1 生成。

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\deploy\Install-DeployRuntime.ps1
.EXAMPLE
.\scripts\deploy\Install-DeployRuntime.ps1 -DetectOnly
.EXAMPLE
$env:HD_REPORT_CENTER_DB_PASSWORD='***'; .\scripts\deploy\Install-DeployRuntime.ps1 -SqlFeatures 'SQLEngine'
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    # 离线安装包目录（含五个规范名安装文件与 MANIFEST.md）；默认为本脚本上两级的 runtime\，即包根 runtime\。
    [string]$RuntimeDirectory,

    # nginx 解压目标根目录；默认 D:\his_med\nginx，目录已含 nginx.exe 时保持不动。
    [string]$NginxInstallRoot = 'D:\his_med\nginx',

    # SQL Server 静默安装的 FEATURES 串；默认含 Conn（sqlcmd 等连接工具，离线机无 SSMS 时的排障入口）。
    # 建库链路本身走 ADO.NET 直连、不依赖 sqlcmd，纯最小化安装可改传 'SQLEngine'。
    [string]$SqlFeatures = 'SQLEngine,Conn',

    # SQL Server 静默安装等待上限（秒）；Express 全新安装常规 10-20 分钟，默认 30 分钟。
    [int]$SqlInstallTimeoutSeconds = 1800,

    # 跳过 SSMS（图形管理工具）安装环节（只检测不装）；SSMS 属可选工具，不装不影响部署运行。
    [switch]$SkipSsms,

    # 跳过 SQL Server 安装环节（只检测不装）；-SkipDatabaseInit 场景由 start-deploy.ps1 自动传入。
    [switch]$SkipSqlServer,

    # 只做检测并输出状态清单，不执行任何安装动作；用于部署前快速盘点目标机环境。
    [switch]$DetectOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# runtime 目录默认解析：包内结构 scripts\deploy\Install-DeployRuntime.ps1，runtime 与 scripts 同级（包根下）。
if ([string]::IsNullOrWhiteSpace($RuntimeDirectory)) {
    $RuntimeDirectory = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\runtime'))
}
$runtimeRoot = [System.IO.Path]::GetFullPath($RuntimeDirectory)

# .NET Framework 4.8 的最小 Release 注册表值：4.8 正式版为 528040（4.8.1 为 533320，更高值同样满足）。
$script:DotNetFx48MinimumRelease = 528040

# 读取 .NET Framework 4.x 的 Release 注册表值：v4\Full 键存在取 Release DWORD，缺失或不可读返回 0。
# -RegistryReleaseValue 用于测试桩注入（数值直接返回）；传 $null 或不传走真实注册表。
# 桩参数用 object 而非 Nullable[int]：PowerShell 会把非空 Nullable 解包成裸值，StrictMode 下访问 HasValue 会抛错。
function Get-DotNetFrameworkRelease {
    param($RegistryReleaseValue)

    if ($null -ne $RegistryReleaseValue) {
        return [int]$RegistryReleaseValue
    }

    $fullKeyPath = 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full'
    if (-not (Test-Path -LiteralPath $fullKeyPath)) {
        return 0
    }

    $releaseValue = Get-ItemProperty -LiteralPath $fullKeyPath -Name Release -ErrorAction SilentlyContinue
    if ($null -eq $releaseValue) {
        return 0
    }

    return [int]$releaseValue.Release
}

# 判断 .NET Framework 4.8 是否已安装：Release 达到 528040 即满足（含 4.8.1 与后续更高版本）。
# -ReleaseValue 桩参数供测试注入（数值直接判定），未提供或传 $null 时按真实注册表判定。
function Test-DotNetFramework48Installed {
    param($ReleaseValue)

    $release = Get-DotNetFrameworkRelease -RegistryReleaseValue $ReleaseValue
    return ($release -ge $script:DotNetFx48MinimumRelease)
}

# 检测 .NET 8 ASP.NET Core 运行时是否已随 Hosting Bundle 安装：解析 dotnet --list-runtimes 输出，
# 存在 Microsoft.AspNetCore.App 8.x 行即视为已装。-ListRuntimesOutput 桩参数供测试注入模拟输出。
function Test-DotNet8AspNetRuntime {
    param([string[]]$ListRuntimesOutput)

    $runtimeLines = $ListRuntimesOutput
    if ($null -eq $runtimeLines) {
        # dotnet 未安装（命令不存在或不可执行）按未安装处理，属预期路径而非异常。
        $runtimeLines = @(& dotnet --list-runtimes 2>$null)
        if ($LASTEXITCODE -ne 0) {
            return $false
        }
    }

    foreach ($line in @($runtimeLines)) {
        if ($line -match '^Microsoft\.AspNetCore\.App\s+8\.') {
            return $true
        }
    }

    return $false
}

# 检测 IIS 的 ASP.NET Core Module V2 本体是否已落地：现代 Hosting Bundle 与独立 ANCM 均装到
# Program Files\IIS\Asp.Net Core Module\V2\aspnetcorev2.dll（V1 时代的 inetsrv\aspnetcore.dll
# 新版 bundle 不再写入，仅作旧式安装兜底）。仅看 dotnet --list-runtimes 会把"运行时已在而 ANCM
# 缺失"（Hosting 先于 IIS 安装，ANCM 无处注册）误判为已装而跳过，导致 IIS 部署阶段必失败；
# 运行时与 ANCM 本体必须同时就绪才算 hosting 组件完整。
# -AncmDllPath 桩参数供测试注入（指向 aspnetcorev2.dll），生产路径恒走真实安装目录。
function Test-AncmInstalled {
    param([string]$AncmDllPath)

    if ($AncmDllPath) {
        return (Test-Path -LiteralPath $AncmDllPath -PathType Leaf)
    }

    $ancmV2Dll = Join-Path ${env:ProgramFiles} 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
    if (Test-Path -LiteralPath $ancmV2Dll -PathType Leaf) {
        return $true
    }

    return (Test-Path -LiteralPath (Join-Path $env:SystemRoot 'System32\inetsrv\aspnetcore.dll') -PathType Leaf)
}

# 读取注册表已登记的 SQL Server 实例名列表：InstalledInstances 键值缺失或不可读返回空数组。
# -InstalledInstances 桩参数供测试注入，生产路径恒走真实注册表。
function Get-SqlServerInstalledInstances {
    param([string[]]$InstalledInstances)

    if ($null -ne $InstalledInstances) {
        return $InstalledInstances
    }

    $instanceKeyPath = 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\InstalledInstances'
    if (-not (Test-Path -LiteralPath $instanceKeyPath)) {
        return @()
    }

    $keyItem = Get-Item -LiteralPath $instanceKeyPath
    return @($keyItem.GetValueNames() | Where-Object { $_ -ne $null })
}

# 双保险检测本机是否已装 SQL Server 实例：Windows 服务名（MSSQLSERVER 与 MSSQL$* 命名实例）
# 或注册表 InstalledInstances 任一命中即视为已装。-ServiceNames 桩参数供测试注入模拟服务清单。
function Test-SqlServerInstancePresent {
    param([string[]]$ServiceNames, [string[]]$InstalledInstances)

    # 形态一：Get-Service 匹配默认实例与命名实例；服务枚举失败按无命中处理。
    $services = $ServiceNames
    if ($null -eq $services) {
        $services = @((Get-Service -ErrorAction SilentlyContinue | ForEach-Object { $_.Name }))
    }
    foreach ($serviceName in $services) {
        if ($serviceName -ieq 'MSSQLSERVER' -or $serviceName -like 'MSSQL$*') {
            return $true
        }
    }

    # 形态二：注册表 InstalledInstances 登记名（覆盖服务被手工停用/删除残留注册的场景）。
    $registeredInstances = Get-SqlServerInstalledInstances -InstalledInstances $InstalledInstances
    return (@($registeredInstances).Count -gt 0)
}

# 校验 SA 密码满足 SQL Server 强密码策略：长度 8-128 且至少包含大小写字母/数字/符号四类中的三类。
# 返回通过与否与失败原因；密码含双引号时一并拒绝（无法在 setup 命令行参数中安全传递）。
function Test-SaPasswordComplexity {
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Password)

    if ($Password.Length -lt 8 -or $Password.Length -gt 128) {
        return @{ Passed = $false; Reason = '密码长度必须为 8-128 个字符' }
    }
    if ($Password.Contains('"')) {
        return @{ Passed = $false; Reason = '密码包含双引号，无法在 SQL setup 命令行中安全传递，请更换密码' }
    }

    # 四类字符计数：大写、小写、数字、其余符号；满足其中三类即通过策略。
    $categoryCount = 0
    if ($Password -cmatch '[A-Z]') { $categoryCount++ }
    if ($Password -cmatch '[a-z]') { $categoryCount++ }
    if ($Password -match '[0-9]') { $categoryCount++ }
    if ($Password -match '[^A-Za-z0-9]') { $categoryCount++ }
    if ($categoryCount -lt 3) {
        return @{ Passed = $false; Reason = '密码必须至少包含大小写字母、数字、符号四类字符中的三类' }
    }

    return @{ Passed = $true; Reason = '' }
}

# 枚举卸载注册表键的全部 DisplayName（含 WOW6432Node）：SSMS 与 VC++ 的已装检测共用。
# 卸载表部分键缺 DisplayName；StrictMode 下直接访问缺失属性会抛错，改经 PSObject.Properties 安全取值。
# -UninstallDisplayNames 桩参数供测试注入，生产路径恒走真实注册表。
function Get-UninstallDisplayNames {
    param([string[]]$UninstallDisplayNames)

    if ($null -ne $UninstallDisplayNames) {
        return $UninstallDisplayNames
    }

    $uninstallPaths = @(
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    )
    return @(Get-ItemProperty -Path $uninstallPaths -ErrorAction SilentlyContinue |
        ForEach-Object {
            $displayNameProperty = $_.PSObject.Properties['DisplayName']
            if ($null -ne $displayNameProperty) {
                $displayNameProperty.Value
            }
        })
}

# 检测 VC++ 2015-2022 x64 运行库是否已安装：卸载表 DisplayName 匹配 (x64) 再发行包。
# 未检测到时返回 $false（安装本身幂等，漏检也无害）。
function Test-VcRedistInstalled {
    param([string[]]$UninstallDisplayNames)

    foreach ($displayName in @(Get-UninstallDisplayNames -UninstallDisplayNames $UninstallDisplayNames)) {
        if ($displayName -match 'Visual C\+\+.*Redistributable.*\(x64\)') {
            return $true
        }
    }

    return $false
}

# 检测 SQL Server Management Studio 是否已安装：卸载表 DisplayName 匹配 SSMS 产品名（任意版本）。
# SSMS 属可选图形管理工具，与主部署链无耦合；-UninstallDisplayNames 桩参数供测试注入。
function Test-SsmsInstalled {
    param([string[]]$UninstallDisplayNames)

    foreach ($displayName in @(Get-UninstallDisplayNames -UninstallDisplayNames $UninstallDisplayNames)) {
        if ($displayName -match 'SQL Server Management Studio') {
            return $true
        }
    }

    return $false
}

# 按 start-deploy.ps1 同款逻辑定位现网 nginx：PATH 中的 nginx.exe 优先，其次逐一探测常见安装目录。
# -CandidateDirectories 桩参数供测试替换候选清单；全部未命中返回 $null。
function Find-NginxInstallDirectory {
    param([string[]]$CandidateDirectories)

    # 形态一：PATH 直接可用（机器配置过 nginx PATH 的场景）。
    $pathCommand = Get-Command 'nginx.exe' -ErrorAction SilentlyContinue
    if ($null -ne $pathCommand) {
        return Split-Path -Parent $pathCommand.Source
    }

    # 形态二：常见安装目录逐一探测，与 start-deploy.ps1 的候选清单保持一致。
    $candidates = $CandidateDirectories
    if ($null -eq $candidates) {
        $candidates = @(
            (Join-Path $env:SystemDrive 'nginx'),
            'D:\nginx',
            (Join-Path $env:SystemDrive 'tools\nginx'),
            (Join-Path $env:ProgramFiles 'nginx'),
            (Join-Path $env:SystemDrive 'nginx-1.28.0')
        )
    }
    foreach ($candidate in $candidates) {
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            continue
        }
        if (Test-Path -LiteralPath (Join-Path $candidate 'nginx.exe') -PathType Leaf) {
            return $candidate
        }
    }

    return $null
}

# 解析包内 runtime 目录中的 nginx zip 文件路径：按 nginx-*.zip 规范名匹配；缺失或多于一个时返回 $null。
function Get-NginxRuntimeZipPath {
    if (-not (Test-Path -LiteralPath $runtimeRoot -PathType Container)) {
        return $null
    }

    $zipFiles = @(Get-ChildItem -LiteralPath $runtimeRoot -Filter 'nginx-*.zip' -File -ErrorAction SilentlyContinue)
    if ($zipFiles.Count -eq 1) {
        return $zipFiles[0].FullName
    }

    return $null
}

# 注释掉新解压 nginx 主配置中的原厂默认 server 块：该块固定 listen 80，而部署目标机必装 IIS
# （80 被 http.sys 占用），会让 nginx -t 整体失败（bind 10013）。从首个“块内含未注释 listen 80;”
# 的 server { 起按大括号配平整块注释；找不到即视为已清理或现场自有配置，原样跳过（幂等）。
# conf 重写必须无 BOM——nginx 不认 BOM（铁律），原配置为 ASCII，用 UTF8 无 BOM 重写安全。
function Disable-NginxStockDefaultServer {
    param([Parameter(Mandatory)][string]$NginxRoot)

    $confPath = Join-Path $NginxRoot 'conf\nginx.conf'
    if (-not (Test-Path -LiteralPath $confPath -PathType Leaf)) {
        return
    }

    $lines = [System.IO.File]::ReadAllLines($confPath)

    # 阶段一：逐个定位 server 块并按大括号配平找块尾，块内含未注释 listen 80 才视为原厂默认块。
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -notmatch '^\s*server\s*\{') {
            continue
        }

        # 大括号配平定位块尾；配不平（异常配置）整体放弃，绝不半截注释主配置。
        $depth = 0
        $blockEnd = -1
        for ($j = $i; $j -lt $lines.Count; $j++) {
            $depth += ([regex]::Matches($lines[$j], '\{')).Count
            $depth -= ([regex]::Matches($lines[$j], '\}')).Count
            if ($depth -le 0) { $blockEnd = $j; break }
        }
        if ($blockEnd -lt 0) {
            return
        }

        $isStock80 = $false
        for ($j = $i; $j -le $blockEnd; $j++) {
            if ($lines[$j] -match '^\s*listen\s+80\s*;') { $isStock80 = $true; break }
        }
        if (-not $isStock80) {
            $i = $blockEnd
            continue
        }

        for ($j = $i; $j -le $blockEnd; $j++) { $lines[$j] = '# ' + $lines[$j] }
        [System.IO.File]::WriteAllLines($confPath, $lines, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host '[nginx] 已注释主配置原厂默认 server 块（listen 80 与部署机 IIS 冲突，避免 nginx -t 整体失败）'
        return
    }
}

# 从 nginx zip 解压出可用的安装根目录：解压到临时目录，定位含 nginx.exe 的层级（zip 内可能带版本子目录），
# 目标根已存在 nginx.exe 时直接跳过返回 $false；目标不存在时逐项移动 zip 内容并返回 $true。
function Expand-NginxRuntimeZip {
    param(
        [Parameter(Mandatory)][string]$ZipPath,
        [Parameter(Mandatory)][string]$TargetRoot
    )

    # 目标已有可用 nginx 时不动（幂等保护，保留现场已有配置）。
    if (Test-Path -LiteralPath (Join-Path $TargetRoot 'nginx.exe') -PathType Leaf) {
        return $false
    }

    # 阶段一：解压到同盘临时目录（Move 跨盘退化为复制，同盘目录交换更快；用完即删）。
    $stagingDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ('hdrc-nginx-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $stagingDirectory -Force | Out-Null
    try {
        Expand-Archive -LiteralPath $ZipPath -DestinationPath $stagingDirectory -Force

        # 阶段二：定位 zip 内含 nginx.exe 的目录（nginx 官方 zip 为 nginx-<版本>/ 一层，兜底向下多找两层）。
        $nginxExeFiles = @(Get-ChildItem -LiteralPath $stagingDirectory -Filter 'nginx.exe' -Recurse -File |
            Select-Object -First 1)
        if ($nginxExeFiles.Count -eq 0) {
            throw "nginx zip 内未找到 nginx.exe：$ZipPath"
        }
        $nginxRoot = $nginxExeFiles[0].DirectoryName

        # 阶段三：整目录搬运到目标根；目标父目录不存在时一并创建。
        $targetParent = Split-Path -Parent $TargetRoot
        if (-not (Test-Path -LiteralPath $targetParent -PathType Container)) {
            New-Item -ItemType Directory -Path $targetParent -Force | Out-Null
        }
        Move-Item -LiteralPath $nginxRoot -Destination $TargetRoot -Force

        # 阶段四：清理原厂默认 server 块（listen 80 与部署机 IIS 冲突），只动刚解压的原版配置。
        Disable-NginxStockDefaultServer -NginxRoot $TargetRoot
        return $true
    }
    finally {
        Remove-Item -LiteralPath $stagingDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 解析现有 MANIFEST.md 中“文件名 -> SHA256”映射：安装前用于校验包内安装包未在拷贝运输中损坏。
# 清单缺失返回空映射（跳过校验但不阻断安装）；表行格式与 Update-DeployRuntime.ps1 生成格式一致。
function Get-RuntimeManifestShaMap {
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

# 校验包内安装文件完整性：文件存在且（清单有记录时）SHA256 与清单一致才算可用。
# 返回布尔可用性，并把不满足原因写入 -ReasonOut；清单无记录时仅校验存在性。
function Test-RuntimeInstallerReady {
    param(
        [Parameter(Mandatory)][string]$FileName,
        [Parameter(Mandatory)][hashtable]$ShaMap
    )

    $filePath = Join-Path $runtimeRoot $FileName
    if (-not (Test-Path -LiteralPath $filePath -PathType Leaf)) {
        return @{ Ready = $false; Reason = "包内缺失 $fileName"; Path = $filePath }
    }

    if ($ShaMap.ContainsKey($FileName)) {
        $actualSha256 = (Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash
        if ($actualSha256 -ne $ShaMap[$FileName]) {
            return @{ Ready = $false; Reason = "SHA256 与 MANIFEST 不符（可能拷贝损坏）"; Path = $filePath }
        }
    }

    return @{ Ready = $true; Reason = ''; Path = $filePath }
}

# 等待安装进程退出并在超时时终止：轮询 HasExited，超时先 SIGTERM 再 SIGKILL，返回最终退出码（超时为 -999）。
function Wait-InstallerProcessExit {
    param(
        [Parameter(Mandatory)][System.Diagnostics.Process]$Process,
        [Parameter(Mandatory)][int]$TimeoutSeconds
    )

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while (-not $Process.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
    }

    if (-not $Process.HasExited) {
        # 超时处理：先优雅结束再强杀，避免留下半死不活的安装进程占用锁。
        try { $Process.Kill() } catch { }
        if (-not $Process.WaitForExit(10000)) {
            try { $Process.Kill($true) } catch { }
        }
        return -999
    }

    return $Process.ExitCode
}

# 输出 SQL Server setup 失败诊断信息：读取官方 Summary.txt 日志尾部，让失败原因（如密码策略、权限）直接可见。
function Write-SqlSetupDiagnostics {
    $summaryPath = Join-Path $env:ProgramFiles 'Microsoft SQL Server\160\Setup Bootstrap\Log\Summary.txt'
    if (-not (Test-Path -LiteralPath $summaryPath -PathType Leaf)) {
        Write-Host "未找到 setup 日志：$summaryPath" -ForegroundColor Yellow
        return
    }

    Write-Host "---- SQL Server setup 日志尾部（$summaryPath）----" -ForegroundColor Yellow
    Get-Content -LiteralPath $summaryPath -Tail 40 | ForEach-Object { Write-Host $_ }
}

# 静默安装 .NET Framework 4.8：等待安装进程结束，0=成功、3010=成功需重启，其他退出码抛错终止。
function Invoke-NetFx48Install {
    param([Parameter(Mandatory)][string]$InstallerPath)

    if ($WhatIfPreference) {
        Write-Host "[WhatIf] 将静默安装 .NET Framework 4.8：$InstallerPath /quiet /norestart" -ForegroundColor Yellow
        return 0
    }

    Write-Host '安装 .NET Framework 4.8（静默，约 2-5 分钟）...' -ForegroundColor DarkGray
    $process = Start-Process -FilePath $InstallerPath -ArgumentList '/quiet', '/norestart' -PassThru -Wait
    if ($process.ExitCode -notin @(0, 3010)) {
        throw ".NET Framework 4.8 安装失败，退出码 $($process.ExitCode)。请检查安装器日志（%Temp% 下 NDP48 日志）后重试。"
    }

    return $process.ExitCode
}

# 静默安装 VC++ 2015-2022 x64 再发行包：重复安装幂等无害，非 0/3010/1638 退出码视为失败。
# 1638（已安装另一版本）同样按成功处理。
function Invoke-VcRedistInstall {
    param([Parameter(Mandatory)][string]$InstallerPath)

    if ($WhatIfPreference) {
        Write-Host "[WhatIf] 将静默安装 VC++ x64 运行库：$InstallerPath /install /quiet /norestart" -ForegroundColor Yellow
        return 0
    }

    Write-Host '安装 VC++ x64 运行库（静默）...' -ForegroundColor DarkGray
    $process = Start-Process -FilePath $InstallerPath -ArgumentList '/install', '/quiet', '/norestart' -PassThru -Wait
    if ($process.ExitCode -notin @(0, 3010, 1638)) {
        throw "VC++ x64 运行库安装失败，退出码 $($process.ExitCode)。"
    }

    return $process.ExitCode
}

# 静默安装/修复 .NET 8 ASP.NET Core Hosting Bundle：覆盖 .NET 运行时与 IIS 的 ASP.NET Core Module V2。
# -Repair 用于"运行时已在而 ANCM 缺失"（Hosting 先于 IIS 安装）场景：/repair 补注册 ANCM，不动既有组件。
# 0=成功、3010=成功需重启；装完由调用方提示 iisreset。
function Invoke-HostingBundleInstall {
    param(
        [Parameter(Mandatory)][string]$InstallerPath,
        [switch]$Repair
    )

    $modeArgs = if ($Repair) { @('/repair', '/quiet', '/norestart') } else { @('/quiet', '/norestart') }
    $modeText = if ($Repair) { '修复安装' } else { '安装' }

    if ($WhatIfPreference) {
        Write-Host "[WhatIf] 将静默$($modeText) .NET 8 Hosting Bundle：$InstallerPath $($modeArgs -join ' ')" -ForegroundColor Yellow
        return 0
    }

    Write-Host "$($modeText) .NET 8 Hosting Bundle（静默，约 2-5 分钟）..." -ForegroundColor DarkGray
    $process = Start-Process -FilePath $InstallerPath -ArgumentList $modeArgs -PassThru -Wait
    if ($process.ExitCode -notin @(0, 3010)) {
        throw ".NET 8 Hosting Bundle $($modeText)失败，退出码 $($process.ExitCode)。"
    }

    return $process.ExitCode
}

# 静默安装 SSMS 20.2.1（可选图形管理工具）：burn 引导器 /install /quiet /norestart，等待至多 30 分钟。
# 退出码 0/3010 成功（3010 需重启），其余抛错；SSMS 失败不阻断主部署，可 -SkipSsms 跳过。
function Invoke-SsmsInstall {
    param([Parameter(Mandatory)][string]$InstallerPath)

    if ($WhatIfPreference) {
        Write-Host "[WhatIf] 将静默安装 SSMS 20.2.1（可选图形管理工具）：$InstallerPath /install /quiet /norestart" -ForegroundColor Yellow
        return 0
    }

    # 阶段一：启动安装进程（窗口隐藏）；burn 引导器先解包再装配，低速磁盘接近 30 分钟属正常，超时强杀。
    Write-Host '安装 SQL Server Management Studio 20.2.1（静默，最长等待 1800 秒）...' -ForegroundColor DarkGray
    $process = Start-Process -FilePath $InstallerPath -ArgumentList '/install', '/quiet', '/norestart' -PassThru -WindowStyle Hidden

    # 阶段二：轮询等待退出；非 0/3010 视为失败。
    $exitCode = Wait-InstallerProcessExit -Process $process -TimeoutSeconds 1800
    if ($exitCode -notin @(0, 3010)) {
        throw "SSMS 安装失败，退出码 $exitCode。SSMS 为可选工具，不影响部署运行；可加 -SkipSsms 跳过后重跑继续部署。"
    }

    return $exitCode
}

# 组装 SQL Server Express 静默安装参数串：默认实例、混合认证、SA 密码来自环境变量、NETWORK SERVICE 服务账户。
# 返回参数数组交给 Start-Process（数组形态由 PowerShell 负责逐项拼接，避免手工引号转义）。
function Build-SqlSetupArguments {
    param(
        [Parameter(Mandatory)][string]$SaPassword,
        [Parameter(Mandatory)][string]$Features
    )

    return @(
        '/Q',
        '/ACTION=Install',
        "/FEATURES=$Features",
        '/INSTANCENAME=MSSQLSERVER',
        '/SECURITYMODE=SQL',
        # SAPWD 手工加引号：PS 5.1 的 Start-Process 不给含空格的参数补引号，密码含空格时会断参；
        # 双引号密码已在复杂度预检中拒绝，引号内不会出现转义歧义。
        ('/SAPWD="' + $SaPassword + '"'),
        '/SQLSYSADMINACCOUNTS=BUILTIN\Administrators',
        '/SQLSVCACCOUNT="NT AUTHORITY\NETWORK SERVICE"',
        '/SQLSVCSTARTUPTYPE=Automatic',
        '/TCPENABLED=1',
        '/IACCEPTSQLSERVERLICENSETERMS',
        '/UPDATEENABLED=0'
    )
}

# 静默安装 SQL Server 2016 Express 默认实例：等待至多 -TimeoutSeconds，0/3010 成功（3010 需重启），
# 其余退出码输出 setup Summary.txt 尾部并抛错。-SaPassword 已由调用方通过强密码策略预检。
function Invoke-SqlExpressInstall {
    param(
        [Parameter(Mandatory)][string]$InstallerPath,
        [Parameter(Mandatory)][string]$SaPassword,
        [Parameter(Mandatory)][string]$Features,
        [Parameter(Mandatory)][int]$TimeoutSeconds
    )

    if ($WhatIfPreference) {
        Write-Host "[WhatIf] 将静默安装 SQL Server 2016 Express（FEATURES=$Features，默认实例 MSSQLSERVER，SA 密码来自环境变量）" -ForegroundColor Yellow
        return 0
    }

    # 阶段一：启动安装进程（独立窗口隐藏），参数串透传给 setup 引擎。
    Write-Host "安装 SQL Server 2016 Express（静默，FEATURES=$Features，最长等待 $TimeoutSeconds 秒）..." -ForegroundColor DarkGray
    $setupArguments = Build-SqlSetupArguments -SaPassword $SaPassword -Features $Features
    $process = Start-Process -FilePath $InstallerPath -ArgumentList $setupArguments -PassThru -WindowStyle Hidden

    # 阶段二：轮询等待退出；超时由 Wait-InstallerProcessExit 终止进程并返回 -999。
    $exitCode = Wait-InstallerProcessExit -Process $process -TimeoutSeconds $TimeoutSeconds
    if ($exitCode -notin @(0, 3010)) {
        Write-SqlSetupDiagnostics
        throw "SQL Server Express 安装失败，退出码 $exitCode。详见上方 setup 日志尾部；密码策略或权限问题修复后重跑本脚本即可续装。"
    }

    return $exitCode
}

# 组件状态结果构造：统一 status 取值（已安装/本次安装/跳过），detail 说明依据或原因。
function New-RuntimeComponentResult {
    param(
        [Parameter(Mandatory)][string]$Component,
        [Parameter(Mandatory)][string]$Status,
        [Parameter(Mandatory)][string]$Detail
    )

    return [pscustomobject]@{
        Component = $Component
        Status    = $Status
        Detail    = $Detail
    }
}

# 输出一条组件状态行：统一格式 [组件] 状态：说明，部署日志逐行可读。
function Write-RuntimeComponentStatus {
    param([Parameter(Mandatory)][pscustomobject]$Result)

    Write-Host ("  [{0}] {1}：{2}" -f $Result.Component, $Result.Status, $Result.Detail)
}

# 主入口：按 NDP48 -> VC++ -> .NET 8 Hosting -> SQL Express -> nginx 顺序检测并按需静默安装。
# 参数集与脚本参数一一对应：脚本尾部以 @PSBoundParameters 溅射调用，缺省项沿用本函数默认值；
# 声明成同形参数是为了让调用方可只传需要覆盖的项（Start-ReportCenterDeploy 预检即按需传参）。
# 返回结果对象（Results 组件状态列表 + NginxPrefix 供部署脚本作为默认 nginx 目录 + RebootRecommended）。
# -WhatIf 下只检测不安装；-DetectOnly 同义且显式跳过所有安装动作。
function Invoke-RuntimeInstall {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        # 与脚本同名参数对齐：runtime 目录缺省沿用脚本已解析的 $runtimeRoot（动态作用域可读）。
        [string]$RuntimeDirectory,
        [string]$NginxInstallRoot = 'D:\his_med\nginx',
        [string]$SqlFeatures = 'SQLEngine,Conn',
        [int]$SqlInstallTimeoutSeconds = 1800,
        [switch]$SkipSsms,
        [switch]$SkipSqlServer,
        [switch]$DetectOnly
    )

    # -RuntimeDirectory 显式传入时覆盖脚本级默认解析值（点源复用场景按需重定向）；空值沿用 $runtimeRoot。
    if (-not [string]::IsNullOrWhiteSpace($RuntimeDirectory)) {
        $runtimeRoot = [System.IO.Path]::GetFullPath($RuntimeDirectory)
    }
    # 阶段一：runtime 目录与完整性清单预读；目录整体缺失时全部组件按“跳过”处理并提示重新打包。
    $manifestShaMap = Get-RuntimeManifestShaMap -ManifestPath (Join-Path $runtimeRoot 'MANIFEST.md')
    $runtimeAvailable = Test-Path -LiteralPath $runtimeRoot -PathType Container
    if (-not $runtimeAvailable) {
        Write-Host "包内 runtime 目录缺失（$runtimeRoot），运行时安装全部跳过；请改用完整部署包或先在开发机执行 Update-DeployRuntime.ps1 重新打包。" -ForegroundColor Yellow
    }

    $results = [System.Collections.Generic.List[pscustomobject]]::new()
    $rebootRecommended = $false
    $nginxPrefix = ''

    # 阶段二：.NET Framework 4.8。Server 2016 默认 4.6.2 不满足，部署安装器 exe 与 SSMS 都依赖 4.7.2+，必须最先处理。
    $fx48Ready = Test-DotNetFramework48Installed
    if ($fx48Ready) {
        $results.Add((New-RuntimeComponentResult -Component 'netfx48' -Status '已安装' -Detail ("Release={0}" -f (Get-DotNetFrameworkRelease))))
    }
    else {
        $installer = Test-RuntimeInstallerReady -FileName 'ndp48-allos.exe' -ShaMap $manifestShaMap
        if (-not $runtimeAvailable -or -not $installer.Ready) {
            $reason = if (-not $runtimeAvailable) { '包内 runtime 目录缺失' } else { $installer.Reason }
            $results.Add((New-RuntimeComponentResult -Component 'netfx48' -Status '跳过' -Detail $reason))
        }
        elseif ($DetectOnly) {
            $results.Add((New-RuntimeComponentResult -Component 'netfx48' -Status '跳过' -Detail '仅检测（-DetectOnly），待安装'))
        }
        elseif ($PSCmdlet.ShouldProcess('.NET Framework 4.8', '静默安装')) {
            $exitCode = Invoke-NetFx48Install -InstallerPath $installer.Path
            $installed = Test-DotNetFramework48Installed
            if ($installed) {
                $rebootRecommended = $true
                $results.Add((New-RuntimeComponentResult -Component 'netfx48' -Status '本次安装' -Detail '安装成功；建议重启机器后重跑本脚本再继续部署'))
            }
            else {
                throw ".NET Framework 4.8 安装进程已退出（退出码 $exitCode），但注册表 Release 仍低于 528040；请重启机器后重跑本脚本。"
            }
        }
    }

    # 阶段三：VC++ x64 运行库。检测是尽力而为（漏检无害，静默安装本身幂等）。
    $vcReady = Test-VcRedistInstalled
    if ($vcReady) {
        $results.Add((New-RuntimeComponentResult -Component 'vc-redist' -Status '已安装' -Detail '注册表已登记 (x64) 再发行包'))
    }
    else {
        $installer = Test-RuntimeInstallerReady -FileName 'vc-redist.x64.exe' -ShaMap $manifestShaMap
        if (-not $runtimeAvailable -or -not $installer.Ready) {
            $reason = if (-not $runtimeAvailable) { '包内 runtime 目录缺失' } else { $installer.Reason }
            $results.Add((New-RuntimeComponentResult -Component 'vc-redist' -Status '跳过' -Detail $reason))
        }
        elseif ($DetectOnly) {
            $results.Add((New-RuntimeComponentResult -Component 'vc-redist' -Status '跳过' -Detail '仅检测（-DetectOnly），待安装'))
        }
        elseif ($PSCmdlet.ShouldProcess('VC++ x64 运行库', '静默安装')) {
            $exitCode = Invoke-VcRedistInstall -InstallerPath $installer.Path
            $results.Add((New-RuntimeComponentResult -Component 'vc-redist' -Status '本次安装' -Detail "安装完成（退出码 $exitCode，幂等可重跑）"))
            if ($exitCode -eq 3010) {
                $rebootRecommended = $true
            }
        }
    }

    # 阶段四：.NET 8 Hosting Bundle。后端 IIS 站点依赖 ASP.NET Core 8 运行时与 ANCM V2，
    # 两者必须同时就绪：只装过运行时、或 Hosting 先于 IIS 安装时 ANCM（inetsrv\aspnetcore.dll）缺失，
    # 此时走 /repair 修复安装补注册；运行时缺失才走常规安装。常规安装前发现 IIS 未就绪时给出预警，
    # 提示装完 IIS 后需以修复模式重跑，避免再次落进"装了 Hosting 却没有 ANCM"的坑。
    $dotNet8Ready = Test-DotNet8AspNetRuntime
    $ancmReady = Test-AncmInstalled
    if ($dotNet8Ready -and $ancmReady) {
        $results.Add((New-RuntimeComponentResult -Component 'dotnet-hosting' -Status '已安装' -Detail 'Microsoft.AspNetCore.App 8.x 运行时与 IIS ANCM 本体均已就绪'))
    }
    else {
        $repairHosting = $dotNet8Ready -and -not $ancmReady
        $installer = Test-RuntimeInstallerReady -FileName 'dotnet-hosting-8.0.34-win.exe' -ShaMap $manifestShaMap
        if (-not $runtimeAvailable -or -not $installer.Ready) {
            # Hosting Bundle 文件名带补丁号，缺失时按规范名模糊匹配包内唯一文件，兼容后续补丁版本重打包。
            $hostingFallback = @(Get-ChildItem -LiteralPath $runtimeRoot -Filter 'dotnet-hosting-8.0.*-win.exe' -File -ErrorAction SilentlyContinue)
            if ($runtimeAvailable -and $hostingFallback.Count -eq 1) {
                $installer = @{ Ready = $true; Reason = ''; Path = $hostingFallback[0].FullName }
            }
            else {
                $reason = if (-not $runtimeAvailable) { '包内 runtime 目录缺失' } else { $installer.Reason }
                $results.Add((New-RuntimeComponentResult -Component 'dotnet-hosting' -Status '跳过' -Detail $reason))
                $installer = $null
            }
        }

        if ($null -ne $installer) {
            if ($repairHosting) {
                Write-Host '检测到 .NET 8 运行时已在但 IIS 的 ASP.NET Core Module 缺失（多因 Hosting 先于 IIS 安装），将执行修复安装。' -ForegroundColor Yellow
            }
            elseif (-not (Test-Path -LiteralPath (Join-Path $env:SystemRoot 'System32\inetsrv\appcmd.exe'))) {
                Write-Host '警告：未检测到 IIS（inetsrv\appcmd.exe 不存在），此时安装 Hosting 不会注册 ANCM；装完 IIS 后请重跑本脚本以修复模式补装。' -ForegroundColor Yellow
            }

            $modeText = if ($repairHosting) { '静默修复安装' } else { '静默安装' }
            $statusText = if ($repairHosting) { '本次修复' } else { '本次安装' }
            $doneText = if ($repairHosting) { '修复完成' } else { '安装完成' }
            if ($DetectOnly) {
                $results.Add((New-RuntimeComponentResult -Component 'dotnet-hosting' -Status '跳过' -Detail "仅检测（-DetectOnly），待$($modeText)"))
            }
            elseif ($PSCmdlet.ShouldProcess('.NET 8 Hosting Bundle', $modeText)) {
                $exitCode = Invoke-HostingBundleInstall -InstallerPath $installer.Path -Repair:$repairHosting
                $results.Add((New-RuntimeComponentResult -Component 'dotnet-hosting' -Status $statusText -Detail "$($doneText)（退出码 $exitCode）；IIS 需 iisreset 加载 ASP.NET Core Module"))
                if ($exitCode -eq 3010) {
                    $rebootRecommended = $true
                }
            }
        }
    }

    # 阶段五：SSMS 20.2.1（可选图形管理工具）。卸载表检测已装；-SkipSsms 只检测不装，失败不阻断主部署。
    if ($SkipSsms) {
        $ssmsInstalled = Test-SsmsInstalled
        $ssmsDetail = if ($ssmsInstalled) { '检测到已有安装' } else { '按 -SkipSsms 跳过安装环节（可选工具，不装不影响部署）' }
        $results.Add((New-RuntimeComponentResult -Component 'ssms' -Status $(if ($ssmsInstalled) { '已安装' } else { '跳过' }) -Detail $ssmsDetail))
    }
    else {
        $ssmsInstalled = Test-SsmsInstalled
        if ($ssmsInstalled) {
            $results.Add((New-RuntimeComponentResult -Component 'ssms' -Status '已安装' -Detail '卸载表已登记 SQL Server Management Studio'))
        }
        else {
            $installer = Test-RuntimeInstallerReady -FileName 'ssms-setup-chs.exe' -ShaMap $manifestShaMap
            if (-not $runtimeAvailable -or -not $installer.Ready) {
                $reason = if (-not $runtimeAvailable) { '包内 runtime 目录缺失' } else { $installer.Reason }
                $results.Add((New-RuntimeComponentResult -Component 'ssms' -Status '跳过' -Detail $reason))
            }
            elseif ($DetectOnly) {
                $results.Add((New-RuntimeComponentResult -Component 'ssms' -Status '跳过' -Detail '仅检测（-DetectOnly），待安装'))
            }
            elseif ($PSCmdlet.ShouldProcess('SQL Server Management Studio 20.2.1', '静默安装')) {
                # SSMS 属可选工具：安装失败降级为“跳过 + 原因”继续后续组件，不阻断主部署链。
                try {
                    $exitCode = Invoke-SsmsInstall -InstallerPath $installer.Path
                    $installedNow = Test-SsmsInstalled
                    if ($installedNow) {
                        $detail = "安装成功（退出码 $exitCode）；开始菜单搜索 SQL Server Management Studio 20 即可使用"
                        if ($exitCode -eq 3010) {
                            $rebootRecommended = $true
                            $detail += '；需重启完成安装'
                        }
                        $results.Add((New-RuntimeComponentResult -Component 'ssms' -Status '本次安装' -Detail $detail))
                    }
                    else {
                        $results.Add((New-RuntimeComponentResult -Component 'ssms' -Status '跳过' -Detail '安装进程已退出但卸载表未登记 SSMS，请检查安装日志'))
                    }
                }
                catch {
                    $results.Add((New-RuntimeComponentResult -Component 'ssms' -Status '跳过' -Detail ('安装未完成：' + $_.Exception.Message)))
                }
            }
        }
    }

    # 阶段六：SQL Server Express。双保险检测已有实例；机器上确无实例且未 -SkipSqlServer 时才静默安装。
    if ($SkipSqlServer) {
        $instancePresent = Test-SqlServerInstancePresent
        $statusDetail = if ($instancePresent) { '检测到已有实例' } else { '按 -SkipSqlServer 跳过安装环节' }
        $results.Add((New-RuntimeComponentResult -Component 'sql-express' -Status $(if ($instancePresent) { '已安装' } else { '跳过' }) -Detail $statusDetail))
    }
    else {
        $instancePresent = Test-SqlServerInstancePresent
        if ($instancePresent) {
            $results.Add((New-RuntimeComponentResult -Component 'sql-express' -Status '已安装' -Detail '复用现有实例，请在部署表单填连接参数'))
        }
        else {
            $installer = Test-RuntimeInstallerReady -FileName 'sqlserver-2016-express-x64.exe' -ShaMap $manifestShaMap
            $saPassword = $env:HD_REPORT_CENTER_DB_PASSWORD
            if (-not $runtimeAvailable -or -not $installer.Ready) {
                $reason = if (-not $runtimeAvailable) { '包内 runtime 目录缺失' } else { $installer.Reason }
                $results.Add((New-RuntimeComponentResult -Component 'sql-express' -Status '跳过' -Detail $reason))
            }
            elseif ($DetectOnly) {
                $results.Add((New-RuntimeComponentResult -Component 'sql-express' -Status '跳过' -Detail '仅检测（-DetectOnly），待安装'))
            }
            elseif ([string]::IsNullOrWhiteSpace($saPassword)) {
                throw ('本机未安装 SQL Server，需要从包内静默安装，但未设置环境变量 HD_REPORT_CENTER_DB_PASSWORD（将作为 SA 密码）。' +
                    '请先在管理员 PowerShell 执行 $env:HD_REPORT_CENTER_DB_PASSWORD=<强密码> 后重跑本脚本；' +
                    '若本次部署不使用本机 SQL，请加 -SkipSqlServer 或在 start-deploy.ps1 使用 -SkipDatabaseInit。')
            }
            else {
                $complexity = Test-SaPasswordComplexity -Password $saPassword
                if (-not $complexity.Passed) {
                    throw ("SA 密码不满足 SQL Server 强密码策略（{0}）。请更换 HD_REPORT_CENTER_DB_PASSWORD 后重跑。" -f $complexity.Reason)
                }

                if ($PSCmdlet.ShouldProcess('SQL Server 2016 Express', '静默安装')) {
                    $exitCode = Invoke-SqlExpressInstall -InstallerPath $installer.Path -SaPassword $saPassword -Features $SqlFeatures -TimeoutSeconds $SqlInstallTimeoutSeconds
                    $installedNow = Test-SqlServerInstancePresent
                    if ($installedNow) {
                        $detail = "安装成功（退出码 $exitCode）；默认实例 MSSQLSERVER，SA 密码来自环境变量，Express 单库上限 10GB"
                        if ($exitCode -eq 3010) {
                            $rebootRecommended = $true
                            $detail += '；需重启完成安装'
                        }
                        $results.Add((New-RuntimeComponentResult -Component 'sql-express' -Status '本次安装' -Detail $detail))
                    }
                    else {
                        throw 'SQL Server Express 安装进程已成功退出，但未检测到实例服务；请检查 setup 日志后重试。'
                    }
                }
            }
        }
    }

    # 阶段七：nginx。先按现网检测逻辑找已装实例，找不到且包内有 zip 时解压到 -NginxInstallRoot。
    $existingNginx = Find-NginxInstallDirectory
    $targetNginxReady = Test-Path -LiteralPath (Join-Path $NginxInstallRoot 'nginx.exe') -PathType Leaf
    if ($null -ne $existingNginx) {
        $nginxPrefix = $existingNginx
        $results.Add((New-RuntimeComponentResult -Component 'nginx' -Status '已安装' -Detail "检测到现网安装：$existingNginx"))
    }
    elseif ($targetNginxReady) {
        $nginxPrefix = $NginxInstallRoot
        $results.Add((New-RuntimeComponentResult -Component 'nginx' -Status '已安装' -Detail "目标目录已就绪：$NginxInstallRoot"))
    }
    else {
        $zipPath = Get-NginxRuntimeZipPath
        if (-not $runtimeAvailable -or $null -eq $zipPath) {
            $reason = if (-not $runtimeAvailable) { '包内 runtime 目录缺失' } else { '包内缺失 nginx-*.zip' }
            $results.Add((New-RuntimeComponentResult -Component 'nginx' -Status '跳过' -Detail $reason))
        }
        elseif ($DetectOnly) {
            $results.Add((New-RuntimeComponentResult -Component 'nginx' -Status '跳过' -Detail '仅检测（-DetectOnly），待解压'))
        }
        elseif ($PSCmdlet.ShouldProcess($NginxInstallRoot, '解压 nginx')) {
            $extracted = Expand-NginxRuntimeZip -ZipPath $zipPath -TargetRoot $NginxInstallRoot
            if ($extracted) {
                $nginxPrefix = $NginxInstallRoot
                $results.Add((New-RuntimeComponentResult -Component 'nginx' -Status '本次安装' -Detail "已解压到 $NginxInstallRoot（该目录将作为部署的 nginx 目录默认值）"))
            }
            else {
                $nginxPrefix = $NginxInstallRoot
                $results.Add((New-RuntimeComponentResult -Component 'nginx' -Status '已安装' -Detail "目标目录已就绪：$NginxInstallRoot"))
            }
        }
    }

    # 阶段八：汇总输出状态清单与后续动作提示，返回结果对象供 start-deploy.ps1 预检阶段取用。
    Write-Host ''
    Write-Host '================ 运行时环境预检结果 ================' -ForegroundColor Cyan
    foreach ($result in $results) {
        Write-RuntimeComponentStatus -Result $result
    }
    if ($rebootRecommended) {
        Write-Host '提示：本次安装涉及需要重启的组件，建议重启机器后重跑本脚本/部署流程再继续。' -ForegroundColor Yellow
    }

    return [pscustomobject]@{
        Results           = $results
        NginxPrefix       = $nginxPrefix
        RebootRecommended = $rebootRecommended
    }
}

# 主流程仅在直接执行（-File 或 & 调用）时运行；被点源（. 调用）时只导入函数定义，供干跑测试与预检复用。
if ($MyInvocation.InvocationName -ne '.') {
    Invoke-RuntimeInstall @PSBoundParameters
}
