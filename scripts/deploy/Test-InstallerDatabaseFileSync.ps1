# 报表中心安装器 Database.json 同步通道反射冒烟测试：
# 通过反射加载安装器程序集，直接驱动 DatabaseConfigFileSync.SyncRuntimeDatabaseJson 的全部分支，
# 验证表单参数同步（DbType+连接串双写）、机器级连接串兜底（仅连接串）、双无降级（不动文件）、
# 包损坏抛错（文件缺失/键行缺失）、注释与编码保真（示例注释不改写、LF/BOM 保真、$ 密码安全）。
# 用法：pwsh -NoProfile -File ./scripts/deploy/Test-InstallerDatabaseFileSync.ps1
# 本脚本只读写 %TEMP% 下的临时目录，绝不触碰真实机器级环境变量与真实部署包。

<#
.SYNOPSIS
安装器 Database.json 同步通道冒烟测试（反射驱动，零机器副作用）。
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 全局断言计数与失败清单：脚本结尾统一汇总输出，失败即以非零退出码结束。
$script:PassCount = 0
$script:Failures = New-Object System.Collections.Generic.List[string]

<#
.SYNOPSIS
断言给定条件成立，失败时记录上下文说明。
#>
function Assert-True {
    param(
        [bool]$Condition,
        [string]$Name,
        [string]$Detail
    )
    if ($Condition) {
        $script:PassCount++
        Write-Host ("  [通过] {0}" -f $Name)
    } else {
        $failureText = ("{0} => {1}" -f $Name, $Detail)
        $script:Failures.Add($failureText)
        Write-Host ("  [失败] " + $failureText)
    }
}

<#
.SYNOPSIS
在临时目录构造一个最小部署包结构（仅 backend\Configuration\Database.json）。
#>
function New-TestPackage {
    param([string]$Root)
    $configDir = Join-Path $Root 'dist\report-center\backend\Configuration'
    New-Item -ItemType Directory -Path $configDir -Force | Out-Null
    Copy-Item -Path (Join-Path $PSScriptRoot '..\..\Admin.NET\Admin.NET.Application\Configuration\Database.json') `
        -Destination (Join-Path $configDir 'Database.json') -Force
}

<#
.SYNOPSIS
经反射构造 DeploymentOptions 并填好 SqlServer 表单参数（指向测试假库，不真连）。
#>
function New-TestOptions {
    param(
        [System.Reflection.Assembly]$Assembly,
        [string]$PackageRoot,
        [string]$DbTypeName
    )
    $optionsType = $Assembly.GetType('HdReportCenter.Setup.DeploymentOptions')
    $options = [Activator]::CreateInstance($optionsType)
    $optionsType.GetField('PackageRoot').SetValue($options, $PackageRoot)
    $enumType = $Assembly.GetType('HdReportCenter.Setup.ReportDatabaseType')
    $optionsType.GetField('DbType').SetValue($options, [Enum]::Parse($enumType, $DbTypeName))
    $optionsType.GetField('DbServer').SetValue($options, '10.20.30.40')
    $optionsType.GetField('DbPort').SetValue($options, 1433)
    $optionsType.GetField('DbName').SetValue($options, 'hd_report_center')
    $optionsType.GetField('DbUser').SetValue($options, 'hd_report')
    return $options
}

<#
.SYNOPSIS
反射调用 SyncRuntimeDatabaseJson：密码经进程环境变量传入，机器级读取恒用注入委托避免碰真实注册表。
结果经脚本级变量 $script:LastLog 传递——函数输出流会把集合对象枚举/字符串化（实测 ret 里躺过
"System.String[]" 字面量），返回值通道不可依赖，零返回是最稳形态。
#>
function Invoke-Sync {
    param(
        [System.Reflection.Assembly]$Assembly,
        $Options,
        [string]$Password,
        [Func[string]]$MachineReader
    )
    $syncType = $Assembly.GetType('HdReportCenter.Setup.DatabaseConfigFileSync')
    $method = $syncType.GetMethod('SyncRuntimeDatabaseJson')
    $script:CapturedLog.Clear()
    $previousPassword = $env:HD_REPORT_CENTER_DB_PASSWORD
    try {
        if ($Password) { $env:HD_REPORT_CENTER_DB_PASSWORD = $Password } else { Remove-Item Env:HD_REPORT_CENTER_DB_PASSWORD -ErrorAction SilentlyContinue }
        $parameters = @($Options, $script:LogSink, $MachineReader)
        $method.Invoke($null, $parameters)
    } finally {
        if ($null -ne $previousPassword) { $env:HD_REPORT_CENTER_DB_PASSWORD = $previousPassword } else { Remove-Item Env:HD_REPORT_CENTER_DB_PASSWORD -ErrorAction SilentlyContinue }
    }

    $script:LastLog = $script:CapturedLog.ToArray()
}

# 日志共享列表与收集委托：脚本顶层一次性创建（顶层作用域 + 单一实例是经 C# 反射调用验证可靠的形态）。
$script:CapturedLog = New-Object System.Collections.Generic.List[string]
$script:LogSink = [Action[string]] { param($m) $script:CapturedLog.Add([string]$m) }

$assemblyPath = Join-Path $PSScriptRoot 'installer\bin\Release\net48\hd-report-center-setup.exe'
Write-Host ("加载安装器程序集：{0}" -f $assemblyPath)
$assembly = [System.Reflection.Assembly]::LoadFrom($assemblyPath)
Write-Host ("程序集版本：{0}" -f $assembly.GetName().Version)

$workspace = Join-Path ([IO.Path]::GetTempPath()) ("hdc-fdsync-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workspace -Force | Out-Null
try {
    # ── 场景一：SqlServer 表单同步（DbType 原值 + 连接串替换 + 注释/编码保真）──
    Write-Host "场景一：SqlServer 表单参数同步"
    $pkg1 = Join-Path $workspace 'pkg1'
    New-TestPackage -Root $pkg1
    $options1 = New-TestOptions -Assembly $assembly -PackageRoot $pkg1 -DbTypeName 'SqlServer'
    Invoke-Sync -Assembly $assembly -Options $options1 -Password 'T3st!2026'
    $log1 = $script:LastLog
    $file1 = Join-Path $pkg1 'dist\report-center\backend\Configuration\Database.json'
    $content1 = Get-Content -Path $file1 -Raw -Encoding UTF8
    Assert-True ($content1 -match '"DbType": "SqlServer"') 'A1 DbType 保持 SqlServer' ($content1 | Select-String 'DbType')
    Assert-True ($content1 -match 'Initial Catalog=hd_report_center') 'A2 连接串已换为表单目标库' '未见 Initial Catalog'
    Assert-True ($content1 -match 'Password=T3st!2026') 'A3 连接串密码已写入' '未见新密码'
    Assert-True (([regex]::Matches($content1, 'Password=T3st!2026')).Count -eq 1) 'A4 连接串仅替换一处' '替换点多于一处'
    Assert-True ($content1 -match '// Oracle 示例') 'A5 头部 Oracle 示例注释保留' '注释丢失'
    Assert-True ($content1 -match '//\s+"DbType": "Oracle"') 'A6 示例注释内的 DbType 值未被改写' '示例注释被误改'
    Assert-True ($content1 -match '// SqlServer，实际密码用环境变量覆盖') 'A7 连接串行尾注释保留' '行内注释丢失'
    $bytes1 = [IO.File]::ReadAllBytes($file1)
    Assert-True ($bytes1[0] -eq 0x7B) 'A8 输出无 BOM（首字节为 {）' ("首字节 0x{0:X2}" -f $bytes1[0])
    Assert-True (-not $content1.Contains("`r")) 'A9 原文件 LF 行尾保真' '出现 CR'
    Assert-True ((@($log1 | Where-Object { $_ -match 'DbType=SqlServer' })).Count -ge 1) 'A10 日志确认同步事实' '日志缺同步确认'

    # ── 场景二：MySql 表单切换（DbType 与连接串双写）──
    Write-Host "场景二：MySql DbType 切换"
    $pkg2 = Join-Path $workspace 'pkg2'
    New-TestPackage -Root $pkg2
    $options2 = New-TestOptions -Assembly $assembly -PackageRoot $pkg2 -DbTypeName 'MySql'
    $options2.DbPort = 3306
    Invoke-Sync -Assembly $assembly -Options $options2 -Password 'T3st!2026'
    $log2 = $script:LastLog
    $content2 = Get-Content -Path (Join-Path $pkg2 'dist\report-center\backend\Configuration\Database.json') -Raw -Encoding UTF8
    Assert-True ($content2 -match '"DbType": "MySql"') 'B1 DbType 切换为 MySql' 'DbType 未切换'
    Assert-True ($content2 -match 'Database=hd_report_center') 'B2 MySql 连接串形态正确' '未见 Database 键'

    # ── 场景三：密码缺失 + 机器级连接串兜底（仅换连接串，DbType 保持）──
    Write-Host "场景三：机器级连接串兜底通道"
    $pkg3 = Join-Path $workspace 'pkg3'
    New-TestPackage -Root $pkg3
    $options3 = New-TestOptions -Assembly $assembly -PackageRoot $pkg3 -DbTypeName 'SqlServer'
    $fallbackReader = [Func[string]] { 'Data Source=兜底机;Initial Catalog=hd_report_center;User ID=hd_report;Password=Ops!Pass' }
    Invoke-Sync -Assembly $assembly -Options $options3 -Password '' -MachineReader $fallbackReader
    $log3 = $script:LastLog
    $content3 = Get-Content -Path (Join-Path $pkg3 'dist\report-center\backend\Configuration\Database.json') -Raw -Encoding UTF8
    Assert-True ($content3 -match 'Data Source=兜底机') 'C1 连接串已换为机器级兜底值' '兜底串未写入'
    Assert-True ($content3 -notmatch 'CHANGE_ME') 'C2 开发占位串已清除' '仍残留 CHANGE_ME'
    Assert-True ($content3 -match '"DbType": "SqlServer"') 'C3 DbType 保持文件原值' 'DbType 被误改'
    Assert-True ((@($log3 | Where-Object { $_ -match '机器级既有连接串' })).Count -ge 1) 'C4 日志声明兜底通道' '日志缺兜底声明'

    # ── 场景四：密码与机器级皆无 → 降级提示且文件不动 ──
    Write-Host "场景四：双无降级"
    $pkg4 = Join-Path $workspace 'pkg4'
    New-TestPackage -Root $pkg4
    $options4 = New-TestOptions -Assembly $assembly -PackageRoot $pkg4 -DbTypeName 'SqlServer'
    $before4 = [IO.File]::ReadAllBytes((Join-Path $pkg4 'dist\report-center\backend\Configuration\Database.json'))
    $nullReader = [Func[string]] { $null }
    Invoke-Sync -Assembly $assembly -Options $options4 -Password '' -MachineReader $nullReader
    $log4 = $script:LastLog
    $after4 = [IO.File]::ReadAllBytes((Join-Path $pkg4 'dist\report-center\backend\Configuration\Database.json'))
    $diff4 = @(Compare-Object $before4 $after4)
    Assert-True ($diff4.Count -eq 0) 'D1 文件字节级未动' '文件被意外改动'
    Assert-True ((@($log4 | Where-Object { $_ -match '跳过后端 Database\.json 同步' })).Count -ge 1) 'D2 日志给出降级提示' '日志缺降级提示'

    # ── 场景五：包损坏自检（文件缺失 / 键行缺失）──
    Write-Host "场景五：包损坏抛错"
    $pkg5 = Join-Path $workspace 'pkg5'
    New-Item -ItemType Directory -Path (Join-Path $pkg5 'dist\report-center\backend') -Force | Out-Null
    $options5 = New-TestOptions -Assembly $assembly -PackageRoot $pkg5 -DbTypeName 'SqlServer'
    $threw5 = $false
    try { Invoke-Sync -Assembly $assembly -Options $options5 -Password 'T3st!2026' | Out-Null } catch { $threw5 = ($_.Exception.InnerException.Message -match '缺少后端数据库配置文件') }
    Assert-True $threw5 'E1 Database.json 缺失按包损坏抛错' '未抛或错因不符'

    $pkg6 = Join-Path $workspace 'pkg6'
    $configDir6 = Join-Path $pkg6 'dist\report-center\backend\Configuration'
    New-Item -ItemType Directory -Path $configDir6 -Force | Out-Null
    Set-Content -Path (Join-Path $configDir6 'Database.json') -Value '{ "DbConnection": { "EnableConsoleSql": false } }' -Encoding UTF8
    $options6 = New-TestOptions -Assembly $assembly -PackageRoot $pkg6 -DbTypeName 'SqlServer'
    $threw6 = $false
    try { Invoke-Sync -Assembly $assembly -Options $options6 -Password 'T3st!2026' | Out-Null } catch { $threw6 = ($_.Exception.InnerException.Message -match 'DbType 键行') }
    Assert-True $threw6 'E2 DbType 键行缺失拒绝半更新' '未抛或错因不符'

    # ── 场景六：密码含 $ 的连接串安全（MatchEvaluator 不做组引用替换）──
    Write-Host "场景六：美元符密码安全"
    $pkg7 = Join-Path $workspace 'pkg7'
    New-TestPackage -Root $pkg7
    $options7 = New-TestOptions -Assembly $assembly -PackageRoot $pkg7 -DbTypeName 'SqlServer'
    Invoke-Sync -Assembly $assembly -Options $options7 -Password 'T3st$2026!'
    $log7 = $script:LastLog
    $content7 = Get-Content -Path (Join-Path $pkg7 'dist\report-center\backend\Configuration\Database.json') -Raw -Encoding UTF8
    Assert-True ($content7 -match 'Password=T3st\$2026!') 'F1 美元符密码原样落盘' '密码被替换串语义改写'
    Assert-True (@($log7 | Where-Object { $_ -match '根目录存在手放' }).Count -eq 0) 'F2 无根目录残留份时不警告' '出现误报警告'

    # ── 场景七：站点根目录残留 Database.json → 同步成功但警告压过风险 ──
    Write-Host "场景七：根目录残留份警告"
    $pkg8 = Join-Path $workspace 'pkg8'
    New-TestPackage -Root $pkg8
    Set-Content -Path (Join-Path $pkg8 'dist\report-center\backend\Database.json') -Value '{ "DbConnection": {} }' -Encoding UTF8
    $options8 = New-TestOptions -Assembly $assembly -PackageRoot $pkg8 -DbTypeName 'SqlServer'
    Invoke-Sync -Assembly $assembly -Options $options8 -Password 'T3st!2026'
    $log8 = $script:LastLog
    Assert-True ((@($log8 | Where-Object { $_ -match '根目录存在手放的 Database\.json' })).Count -eq 1) 'G1 根目录残留份触发压过警告' '警告缺失'
    Assert-True ((@($log8 | Where-Object { $_ -match 'DbType=SqlServer' })).Count -ge 1) 'G2 同步本身照常完成' '同步被警告中断'
} finally {
    Remove-Item -Path $workspace -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
if ($script:Failures.Count -gt 0) {
    Write-Host ("冒烟测试失败 {0}/{1} 项：" -f $script:Failures.Count, ($script:PassCount + $script:Failures.Count))
    $script:Failures | ForEach-Object { Write-Host ("  - " + $_) }
    exit 1
}

Write-Host ("冒烟测试全部通过：{0} 项断言全绿。" -f $script:PassCount)
exit 0
