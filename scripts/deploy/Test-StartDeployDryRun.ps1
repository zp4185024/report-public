<#
.SYNOPSIS
一键部署脚本 5.1 干跑回归门：在本机用 Windows PowerShell 5.1 真实执行 start-deploy.ps1 全流程（WhatIf 计划模式），部署链任何语法/变量/编码类错误当场拦下，不再堆到目标服务器上才炸。

.DESCRIPTION
本机通常没有 IIS 角色与管理员令牌，直接干跑会在管理员预检就中断，部署链深处的代码从未被执行到。
本脚本在临时目录组装包同构结构并做两处桩替换（仅作用于副本，不改仓库脚本）：
  1. 副本 start-deploy.ps1 的管理员校验 throw 行替换为提示行（本机非管理员）；
  2. 副本脚本统一转为 UTF-8 with BOM，保证 5.1 对中文的解析与包内脚本完全一致。
随后以 powershell.exe 5.1 + -Yes -WhatIf -SkipDatabaseInit -OpenFirewallPorts 执行：
WhatIf 让 IIS/nginx/防火墙各环节只打印计划不实施，覆盖 Invoke-IisDeployment 返回后的成败检查、
nginx 计划分支、防火墙计划分支与摘要输出——正是上次在服务器上炸掉的代码路径。

新增覆盖（离线运行时预检链路）：
  - 点源沙箱内 Install-DeployRuntime.ps1，对纯检测函数做桩输入单元测试（NDP48 Release 阈值、
    .NET 8 运行时输出解析、SQL 实例双保险检测、SA 密码复杂度、VC++ 卸载表匹配、nginx 目录探测、
    zip 解压与 MANIFEST 哈希表解析），全部断言在测试进程内完成；
  - 基线干跑断言运行时预检清单已输出（沙箱无 runtime 目录时全部按“跳过”降级，不阻断部署链）；
  - -SkipRuntimeInstall 变体干跑断言预检环节整体跳过。

.EXAMPLE
pwsh -NoProfile -File ./scripts/deploy/Test-StartDeployDryRun.ps1
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 子进程按 UTF-8 输出（沙箱内已强制），父进程同步按 UTF-8 解码，否则 5.1 输出会按 ANSI 读成乱码。
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$deployDir = $PSScriptRoot
$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $deployDir '..\..'))

# 组装与部署包同构的临时目录并生成打桩副本：管理员校验放行 + 输出编码 UTF-8，全部转 5.1 必需的 BOM。
function New-DryRunSandbox {
    $sandbox = Join-Path ([System.IO.Path]::GetTempPath()) ('hdrc-dryrun-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    foreach ($relative in @('scripts\deploy\nginx', 'scripts\database', 'dist\report-center\backend', 'dist\report-center\frontend')) {
        New-Item -ItemType Directory -Path (Join-Path $sandbox $relative) -Force | Out-Null
    }

    # 前后端占位产物：Deploy 的路径校验只需要文件存在，干跑不读取内容。
    New-Item -ItemType File -Path (Join-Path $sandbox 'dist\report-center\backend\Admin.NET.Web.Entry.dll') -Force | Out-Null
    New-Item -ItemType File -Path (Join-Path $sandbox 'dist\report-center\frontend\index.html') -Force | Out-Null

    # 复制部署链脚本：相对结构与包内一致，保证脚本内的仓库根推导在沙箱里同样成立。
    # Install-DeployRuntime.ps1 是 start-deploy.ps1 运行时预检的子脚本，必须随沙箱进包内同位目录。
    $copyTargets = @(
        @{ Source = 'Start-ReportCenterDeploy.ps1'; Target = 'start-deploy.ps1' },
        @{ Source = 'Deploy-ReportCenterIis.ps1'; Target = 'scripts\deploy\Deploy-ReportCenterIis.ps1' },
        @{ Source = 'Install-DeployRuntime.ps1'; Target = 'scripts\deploy\Install-DeployRuntime.ps1' },
        @{ Source = 'New-ReportCenterNginxConfig.ps1'; Target = 'scripts\deploy\New-ReportCenterNginxConfig.ps1' },
        @{ Source = 'nginx\report-center.conf.template'; Target = 'scripts\deploy\nginx\report-center.conf.template' }
    )
    foreach ($target in $copyTargets) {
        Copy-Item -LiteralPath (Join-Path $deployDir $target.Source) -Destination (Join-Path $sandbox $target.Target) -Force
    }

    # 桩一：管理员校验放行（本机非管理员）。按行内标记定位整行替换，不依赖引号形态；找不到标记直接失败。
    $startPath = Join-Path $sandbox 'start-deploy.ps1'
    $stubLines = [System.Collections.Generic.List[string]]::new()
    $stubLines.AddRange([string[]][System.IO.File]::ReadAllLines($startPath, [System.Text.UTF8Encoding]::new($false)))
    $stubApplied = $false
    $strictModeIndex = -1
    for ($lineIndex = 0; $lineIndex -lt $stubLines.Count; $lineIndex++) {
        if ($stubLines[$lineIndex].Contains('一键部署需要管理员权限')) {
            $stubLines[$lineIndex] = "        Write-Host '[DryRun] 已跳过管理员校验（干跑桩）'"
            $stubApplied = $true
        }

        if ($stubLines[$lineIndex] -like 'Set-StrictMode*') {
            $strictModeIndex = $lineIndex
        }
    }

    if (-not $stubApplied -or $strictModeIndex -lt 0) {
        throw '干跑桩替换失败：仓库 start-deploy.ps1 中找不到管理员校验行或 Set-StrictMode 行，请同步更新 Test-StartDeployDryRun.ps1 的桩逻辑。'
    }

    # 输出编码语句只能插在 Set-StrictMode 之后：[CmdletBinding()]param() 必须是脚本第一条语句，
    # 任何先于它的可执行语句都会让整个 param 块在 5.1 下报“意外的属性 CmdletBinding”。
    $stubLines.Insert($strictModeIndex + 1, '[Console]::OutputEncoding = [System.Text.Encoding]::UTF8')
    $startText = ([string]::Join("`r`n", $stubLines) + "`r`n")
    [System.IO.File]::WriteAllText($startPath, $startText, [System.Text.UTF8Encoding]::new($true))

    # 全部副本转 UTF-8 with BOM：与打包产物一致，排除 5.1 无 BOM 按 ANSI 读中文毁语法的干扰。
    $utf8WithBom = [System.Text.UTF8Encoding]::new($true)
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    $copiedScripts = @(Get-ChildItem -LiteralPath (Join-Path $sandbox 'scripts') -Recurse -File -Filter *.ps1)
    foreach ($scriptFile in @($copiedScripts)) {
        $text = [System.IO.File]::ReadAllText($scriptFile.FullName, $utf8NoBom)
        [System.IO.File]::WriteAllText($scriptFile.FullName, $text, $utf8WithBom)
    }

    return $sandbox
}

# 以 Windows PowerShell 5.1 执行沙箱内 start-deploy.ps1 的 WhatIf 干跑：覆盖 IIS 成败检查、nginx 与防火墙计划分支。
# -ExtraArguments 供变体用例追加开关（如 -SkipRuntimeInstall），保持基线用例参数不变。
function Invoke-DryRun {
    param(
        [Parameter(Mandatory)][string]$Sandbox,
        [string[]]$ExtraArguments = @()
    )

    $arguments = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass',
        '-File', (Join-Path $Sandbox 'start-deploy.ps1'),
        '-Yes', '-WhatIf', '-SkipDatabaseInit', '-OpenFirewallPorts'
    )
    if ($ExtraArguments.Count -gt 0) {
        $arguments += $ExtraArguments
    }
    $output = & powershell.exe @arguments 2>&1 | ForEach-Object { $_.ToString() }
    $exitCode = $LASTEXITCODE

    return [pscustomobject]@{ ExitCode = $exitCode; Output = $output }
}

# 断言辅助：条件为假时记录失败并打印现场值；最终按失败数决定整体退出码。
# Failures 允许空集合传入（Mandatory 默认拒绝空集合，测试初期无失败记录是常态）。
function Assert-TestCondition {
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][System.Collections.Generic.List[string]]$Failures,
        [Parameter(Mandatory)][string]$Description,
        [Parameter(Mandatory)][bool]$Condition
    )

    if ($Condition) {
        Write-Host "  [通过] $Description" -ForegroundColor DarkGray
    }
    else {
        Write-Host "  [失败] $Description" -ForegroundColor Red
        $Failures.Add($Description)
    }
}

# 点源沙箱内 Install-DeployRuntime.ps1 并对纯检测函数做桩输入单元测试：
# 覆盖 NDP48 Release 阈值、.NET 8 运行时输出解析、SQL 实例双保险、SA 密码复杂度、VC++ 卸载表匹配、
# nginx 候选目录探测、nginx zip 解压与 MANIFEST 哈希表解析；全部只读或只动临时目录，不触碰系统状态。
# 点源同时验证“被点源只导入函数定义、不触发主流程”的守卫行为（若守卫失效本函数会在导入时触发安装路径）。
function Invoke-PureFunctionTests {
    param(
        [Parameter(Mandatory)][string]$Sandbox,
        [Parameter(Mandatory)][AllowEmptyCollection()][System.Collections.Generic.List[string]]$Failures
    )

    # 阶段一：点源导入函数定义（守卫应阻止主流程执行）。
    . (Join-Path $Sandbox 'scripts\deploy\Install-DeployRuntime.ps1')

    # 阶段二：NDP48 Release 注册表阈值——4.8=528040 起，Server 2016 出厂的 4.6.2=394802 不达标。
    Assert-TestCondition -Failures $Failures -Description 'NDP48 Release=528040 判定已安装' `
        -Condition ((Test-DotNetFramework48Installed -ReleaseValue 528040) -eq $true)
    Assert-TestCondition -Failures $Failures -Description 'NDP48 Release=533320(4.8.1) 判定已安装' `
        -Condition ((Test-DotNetFramework48Installed -ReleaseValue 533320) -eq $true)
    Assert-TestCondition -Failures $Failures -Description 'NDP48 Release=394802(4.6.2) 判定未安装' `
        -Condition ((Test-DotNetFramework48Installed -ReleaseValue 394802) -eq $false)
    Assert-TestCondition -Failures $Failures -Description 'NDP48 Release=0(键缺失) 判定未安装' `
        -Condition ((Test-DotNetFramework48Installed -ReleaseValue 0) -eq $false)

    # 阶段三：.NET 8 ASP.NET Core 运行时输出解析——按 dotnet --list-runtimes 的行格式匹配。
    $hostingPresentOutput = @(
        'Microsoft.AspNetCore.App 8.0.11 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]',
        'Microsoft.NETCore.App 8.0.11 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]'
    )
    $hostingAbsentOutput = @('Microsoft.NETCore.App 6.0.36 [C:\dotnet\shared\Microsoft.NETCore.App]')
    Assert-TestCondition -Failures $Failures -Description '.NET 8 AspNetCore.App 在列判定已安装' `
        -Condition ((Test-DotNet8AspNetRuntime -ListRuntimesOutput $hostingPresentOutput) -eq $true)
    Assert-TestCondition -Failures $Failures -Description '仅 .NET 6 运行时判定未安装' `
        -Condition ((Test-DotNet8AspNetRuntime -ListRuntimesOutput $hostingAbsentOutput) -eq $false)

    # 阶段四：SQL 实例双保险——服务名命中、命名实例通配命中、注册表登记命中、双双为空判定未装。
    Assert-TestCondition -Failures $Failures -Description 'SQL 默认实例服务名命中' `
        -Condition ((Test-SqlServerInstancePresent -ServiceNames @('MSSQLSERVER', 'W3SVC') -InstalledInstances @()) -eq $true)
    Assert-TestCondition -Failures $Failures -Description 'SQL 命名实例 MSSQL$* 通配命中' `
        -Condition ((Test-SqlServerInstancePresent -ServiceNames @('MSSQL$SQLEXPRESS') -InstalledInstances @()) -eq $true)
    Assert-TestCondition -Failures $Failures -Description '注册表 InstalledInstances 登记命中' `
        -Condition ((Test-SqlServerInstancePresent -ServiceNames @('W3SVC') -InstalledInstances @('MSSQLSERVER')) -eq $true)
    Assert-TestCondition -Failures $Failures -Description '无服务无登记判定未安装' `
        -Condition ((Test-SqlServerInstancePresent -ServiceNames @('W3SVC') -InstalledInstances @()) -eq $false)

    # 阶段五：SA 密码强策略——长度、三类字符、双引号拒绝等边界。
    Assert-TestCondition -Failures $Failures -Description 'SA 密码 Abcdef1! 通过强策略' `
        -Condition ((Test-SaPasswordComplexity -Password 'Abcdef1!').Passed -eq $true)
    Assert-TestCondition -Failures $Failures -Description 'SA 密码过短被拒' `
        -Condition ((Test-SaPasswordComplexity -Password 'Ab1!').Passed -eq $false)
    Assert-TestCondition -Failures $Failures -Description 'SA 密码仅一类字符被拒' `
        -Condition ((Test-SaPasswordComplexity -Password 'abcdefgh').Passed -eq $false)
    Assert-TestCondition -Failures $Failures -Description 'SA 密码两类字符被拒' `
        -Condition ((Test-SaPasswordComplexity -Password 'AbcdefgH').Passed -eq $false)
    Assert-TestCondition -Failures $Failures -Description 'SA 密码含双引号被拒' `
        -Condition ((Test-SaPasswordComplexity -Password 'Abcdef1!"').Passed -eq $false)
    Assert-TestCondition -Failures $Failures -Description 'SA 密码超 128 字符被拒' `
        -Condition ((Test-SaPasswordComplexity -Password ('Ab1!' * 40)).Passed -eq $false)

    # 阶段六：VC++ 卸载表 DisplayName 匹配——x64 命中、x86 不命中。
    Assert-TestCondition -Failures $Failures -Description 'VC++ x64 卸载表命中' `
        -Condition ((Test-VcRedistInstalled -UninstallDisplayNames @('Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33130')) -eq $true)
    Assert-TestCondition -Failures $Failures -Description 'VC++ 仅 x86 不命中' `
        -Condition ((Test-VcRedistInstalled -UninstallDisplayNames @('Microsoft Visual C++ 2015-2022 Redistributable (x86) - 14.38')) -eq $false)

    # 阶段六点五：SSMS 卸载表 DisplayName 匹配——SSMS 产品名命中（含版本号形态）、无关名称不命中、
    # SSMS 与 VC++ 检测互不串扰（VC++ 显示名不应命中 SSMS）。
    Assert-TestCondition -Failures $Failures -Description 'SSMS 卸载表命中（SQL Server Management Studio - 20.2.1）' `
        -Condition ((Test-SsmsInstalled -UninstallDisplayNames @('Microsoft SQL Server Management Studio - 20.2.1')) -eq $true)
    Assert-TestCondition -Failures $Failures -Description 'SSMS 卸载表命中（SQL Server Management Studio 20 中文形态）' `
        -Condition ((Test-SsmsInstalled -UninstallDisplayNames @('SQL Server Management Studio 20 (zh-CN)')) -eq $true)
    Assert-TestCondition -Failures $Failures -Description 'SSMS 无关 DisplayName 不命中' `
        -Condition ((Test-SsmsInstalled -UninstallDisplayNames @('Microsoft Visual C++ 2015-2022 Redistributable (x64)', 'nginx 1.30.6')) -eq $false)
    Assert-TestCondition -Failures $Failures -Description 'SSMS 空清单不命中' `
        -Condition ((Test-SsmsInstalled -UninstallDisplayNames @()) -eq $false)

    # 阶段七：nginx 候选目录探测——桩目录含 nginx.exe 应命中，空清单返回 null。
    $stubNginxRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('hdrc-nginxstub-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path (Join-Path $stubNginxRoot 'conf') -Force | Out-Null
    New-Item -ItemType File -Path (Join-Path $stubNginxRoot 'nginx.exe') -Force | Out-Null
    try {
        # 不存在的候选路径放在真实盘符下：不存在的盘符在 $ErrorActionPreference=Stop 时 Test-Path 会直接抛错。
        $missingCandidate = Join-Path ([System.IO.Path]::GetTempPath()) 'definitely-missing-nginx-root'
        $foundNginx = Find-NginxInstallDirectory -CandidateDirectories @($missingCandidate, $stubNginxRoot)
        Assert-TestCondition -Failures $Failures -Description 'nginx 桩候选目录命中含 nginx.exe 的目录' `
            -Condition (($null -ne $foundNginx) -and ((Test-Path -LiteralPath (Join-Path $foundNginx 'nginx.exe') -PathType Leaf)))
        Assert-TestCondition -Failures $Failures -Description 'nginx 候选全空返回 null' `
            -Condition (($null -eq (Find-NginxInstallDirectory -CandidateDirectories @($missingCandidate))) -or
                ($null -ne (Get-Command 'nginx.exe' -ErrorAction SilentlyContinue)))
    }
    finally {
        Remove-Item -LiteralPath $stubNginxRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 阶段八：nginx zip 解压——构造官方 zip 同构（nginx-<版本>/ 根 + conf/nginx.conf）并解压到目标根。
    $zipStaging = Join-Path ([System.IO.Path]::GetTempPath()) ('hdrc-zipstage-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $zipTarget = Join-Path ([System.IO.Path]::GetTempPath()) ('hdrc-ziptarget-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path (Join-Path $zipStaging 'nginx-1.30.6\conf') -Force | Out-Null
    New-Item -ItemType File -Path (Join-Path $zipStaging 'nginx-1.30.6\nginx.exe') -Force | Out-Null
    New-Item -ItemType File -Path (Join-Path $zipStaging 'nginx-1.30.6\conf\nginx.conf') -Force | Out-Null
    $stubZipPath = Join-Path $zipStaging 'nginx-1.30.6.zip'
    Compress-Archive -Path (Join-Path $zipStaging 'nginx-1.30.6') -DestinationPath $stubZipPath -Force
    try {
        $extracted = Expand-NginxRuntimeZip -ZipPath $stubZipPath -TargetRoot $zipTarget
        Assert-TestCondition -Failures $Failures -Description 'nginx zip 解压后目标根含 nginx.exe 与 conf\nginx.conf' `
            -Condition (($extracted -eq $true) -and
                (Test-Path -LiteralPath (Join-Path $zipTarget 'nginx.exe') -PathType Leaf) -and
                (Test-Path -LiteralPath (Join-Path $zipTarget 'conf\nginx.conf') -PathType Leaf))
        $secondCall = Expand-NginxRuntimeZip -ZipPath $stubZipPath -TargetRoot $zipTarget
        Assert-TestCondition -Failures $Failures -Description 'nginx 目标已就绪时重复解压返回 false（幂等保护）' `
            -Condition ($secondCall -eq $false)
    }
    finally {
        Remove-Item -LiteralPath $zipStaging -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $zipTarget -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 阶段九：MANIFEST 哈希表解析——表行提取文件名到大写 SHA256，非表行忽略。
    $stubManifestPath = Join-Path ([System.IO.Path]::GetTempPath()) ('hdrc-manifest-' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.md')
    $stubSha256 = 'A' * 64
    $stubSha256Zip = ('b' * 64).ToUpperInvariant()
    @(
        '# 清单',
        '',
        '| 文件名 | 版本 | 来源 | 字节 | SHA256 | 核对 | 备注 |',
        '| --- | --- | --- | --- | --- | --- | --- |',
        ("| ndp48-allos.exe | 4.8 | https://example.com | 1 | $stubSha256 | 已核对 | - |"),
        ("| nginx-1.30.6.zip | 1.30.6 | https://example.com | 2 | $stubSha256Zip | 未核对 | - |"),
        '| 这行缺规范扩展名 | x | x | 0 | ' + ('c' * 64) + ' | - | - |'
    ) | Set-Content -LiteralPath $stubManifestPath -Encoding UTF8
    try {
        $shaMap = Get-RuntimeManifestShaMap -ManifestPath $stubManifestPath
        Assert-TestCondition -Failures $Failures -Description 'MANIFEST 解析出两条规范名记录且 SHA256 大写归一' `
            -Condition (($shaMap.Count -eq 2) -and ($shaMap['ndp48-allos.exe'] -eq $stubSha256) -and ($shaMap['nginx-1.30.6.zip'] -eq $stubSha256Zip))
        $emptyMap = Get-RuntimeManifestShaMap -ManifestPath (Join-Path ([System.IO.Path]::GetTempPath()) ('hdrc-none-' + [guid]::NewGuid().ToString('N')))
        Assert-TestCondition -Failures $Failures -Description 'MANIFEST 缺失时返回空映射不抛错' `
            -Condition ($emptyMap.Count -eq 0)
    }
    finally {
        Remove-Item -LiteralPath $stubManifestPath -Force -ErrorAction SilentlyContinue
    }
}

# 以 5.1 直接执行沙箱内 Install-DeployRuntime.ps1 变体：覆盖 -SkipSsms 与 -DetectOnly 等 SSMS 环节开关。
# 运行时目录锚定沙箱内必然不存在的路径，保证全部组件按“跳过”降级，绝不触发真实安装。
function Invoke-RuntimeScriptDryRun {
    param(
        [Parameter(Mandatory)][string]$Sandbox,
        [string[]]$ExtraArguments = @()
    )

    $arguments = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass',
        '-File', (Join-Path $Sandbox 'scripts\deploy\Install-DeployRuntime.ps1'),
        '-RuntimeDirectory', (Join-Path $Sandbox 'runtime-not-exist')
    )
    if ($ExtraArguments.Count -gt 0) {
        $arguments += $ExtraArguments
    }
    $output = & powershell.exe @arguments 2>&1 | ForEach-Object { $_.ToString() }
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
}

# 主流程：组装沙箱 -> 纯函数单元测试 -> 5.1 基线干跑（含运行时预检降级断言）-> -SkipRuntimeInstall 变体 -> 结论。
function Invoke-StartDeployDryRunTest {
    # 阶段一：组装打桩沙箱。
    $sandbox = New-DryRunSandbox

    $failures = [System.Collections.Generic.List[string]]::new()

    # 阶段二：点源沙箱内 Install-DeployRuntime.ps1 做纯函数桩测试（同时验证点源守卫不触发主流程）。
    Write-Host '---- Install-DeployRuntime 纯函数单元测试 ----' -ForegroundColor Cyan
    try {
        Invoke-PureFunctionTests -Sandbox $sandbox -Failures $failures
    }
    catch {
        Write-Host ("纯函数单元测试异常：{0}" -f $_.Exception.Message) -ForegroundColor Red
        $failures.Add('Invoke-PureFunctionTests 抛出异常：' + $_.Exception.Message)
    }

    # 阶段三：5.1 真实执行基线干跑并判定。退出码非零即部署链仍有错误（如 StrictMode 未定义变量、语法毁损）。
    Write-Host '---- start-deploy.ps1 5.1 基线干跑（沙箱无 runtime 目录，预检应全部降级跳过） ----' -ForegroundColor Cyan
    $result = Invoke-DryRun -Sandbox $sandbox
    $outputText = ($result.Output -join "`r`n")
    Write-Host $outputText
    Assert-TestCondition -Failures $failures -Description '基线干跑退出码为 0' -Condition ($result.ExitCode -eq 0)
    Assert-TestCondition -Failures $failures -Description '基线干跑输出部署摘要（整链走完）' -Condition ($outputText -like '*报表中心部署摘要*')
    Assert-TestCondition -Failures $failures -Description '基线干跑输出运行时预检清单' -Condition ($outputText -like '*运行时环境预检结果*')
    Assert-TestCondition -Failures $failures -Description '基线干跑运行时组件按“跳过”降级未阻断部署' -Condition ($outputText -like '*跳过*包内 runtime 目录缺失*')
    Assert-TestCondition -Failures $failures -Description '基线干跑输出 ssms 组件状态行（可选工具一并盘点）' -Condition ($outputText.Contains('[ssms]'))

    # 阶段四点五：Install-DeployRuntime.ps1 直跑变体——覆盖 -SkipSsms 与 -DetectOnly 的 SSMS 环节降级。
    Write-Host '---- Install-DeployRuntime.ps1 5.1 直跑变体（-DetectOnly 与 -SkipSsms） ----' -ForegroundColor Cyan
    $detectResult = Invoke-RuntimeScriptDryRun -Sandbox $sandbox -ExtraArguments @('-DetectOnly')
    $detectText = ($detectResult.Output -join "`r`n")
    Write-Host $detectText
    Assert-TestCondition -Failures $failures -Description '直跑 -DetectOnly 退出码为 0' -Condition ($detectResult.ExitCode -eq 0)
    Assert-TestCondition -Failures $failures -Description '直跑 -DetectOnly 输出 ssms 组件状态行' -Condition ($detectText.Contains('[ssms]'))
    $skipSsmsResult = Invoke-RuntimeScriptDryRun -Sandbox $sandbox -ExtraArguments @('-SkipSsms', '-DetectOnly')
    $skipSsmsText = ($skipSsmsResult.Output -join "`r`n")
    Write-Host $skipSsmsText
    Assert-TestCondition -Failures $failures -Description '直跑 -SkipSsms 退出码为 0' -Condition ($skipSsmsResult.ExitCode -eq 0)
    Assert-TestCondition -Failures $failures -Description '直跑 -SkipSsms 输出 ssms 组件状态行且不执行安装' `
        -Condition (($skipSsmsText.Contains('[ssms]')) -and (-not ($skipSsmsText.Contains('本次安装'))))

    # 阶段四：-SkipRuntimeInstall 变体干跑。预检整体跳过，其余链路行为必须与基线完全一致。
    Write-Host '---- start-deploy.ps1 5.1 变体干跑（-SkipRuntimeInstall） ----' -ForegroundColor Cyan
    $skipResult = Invoke-DryRun -Sandbox $sandbox -ExtraArguments @('-SkipRuntimeInstall')
    $skipOutputText = ($skipResult.Output -join "`r`n")
    Write-Host $skipOutputText
    Assert-TestCondition -Failures $failures -Description '变体干跑退出码为 0' -Condition ($skipResult.ExitCode -eq 0)
    Assert-TestCondition -Failures $failures -Description '变体干跑输出部署摘要（其余链路不受影响）' -Condition ($skipOutputText -like '*报表中心部署摘要*')
    Assert-TestCondition -Failures $failures -Description '变体干跑明确提示运行时预检已跳过' -Condition ($skipOutputText -like '*跳过包内运行时预检安装*')
    Assert-TestCondition -Failures $failures -Description '变体干跑未输出运行时预检清单' -Condition (-not ($skipOutputText -like '*运行时环境预检结果*'))

    try {
        Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
    }
    catch {
        Write-Host '干跑沙箱清理失败（临时目录遗留，不影响结论）。' -ForegroundColor Yellow
    }

    # 阶段五：汇总结论——任一断言失败即整体失败，退出码 1 供 CI 拦截。
    if ($failures.Count -gt 0) {
        Write-Host ("干跑回归门未通过：{0} 项断言失败，详见上方输出。" -f $failures.Count) -ForegroundColor Red
        exit 1
    }

    Write-Host '干跑回归门通过：纯函数单元测试、5.1 基线干跑与 -SkipRuntimeInstall 变体全部通过。' -ForegroundColor Green
}

Invoke-StartDeployDryRunTest
