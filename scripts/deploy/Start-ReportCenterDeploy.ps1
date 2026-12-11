<#
.SYNOPSIS
报表中心部署包一键启动脚本：在目标服务器上完成 IIS 后端站点部署、数据库自动初始化，并把前端挂到机器现有的 nginx 上。

.DESCRIPTION
本脚本随部署包分发，位于包根目录（start-deploy.ps1），按以下顺序编排：

  阶段一：校验管理员权限与数据库密码环境变量（HD_REPORT_CENTER_DB_PASSWORD）。
  阶段一点五：包内运行时预检（Install-DeployRuntime.ps1）——按 NDP48 → VC++ x64 → .NET 8 Hosting Bundle →
          SQL Server Express → nginx 顺序检测，缺失项从包内 runtime\ 静默安装（-SkipRuntimeInstall 可跳过）；
          包内解压或检测到的 nginx 目录作为后续 -NginxPrefix 默认值，目标机完全离线亦可部署。
  阶段二：调用包内 scripts\deploy\Deploy-ReportCenterIis.ps1 部署后端 IIS 站点，
          并按 -DbType 自动初始化数据库（SqlServer/Oracle/MySql，前端 IIS 站点恒跳过）。
  阶段三：检测机器上已安装的 nginx，在其配置目录写入独立的 hd-report-center.conf
          （前端静态 + /api 反代），并在主 nginx.conf 的 http{} 中追加一行 include——
          原配置只增不改，修改前自动备份，nginx -t 失败自动回滚。
  阶段四：nginx -t 验证通过后 reload（或首次启动），最后输出访问地址摘要。

交互说明：默认交互模式，nginx 目录与每个写入动作都会提示确认（回车接受默认值）；
所有参数都显式给出或加 -Yes 时进入无人值守模式，检测不到 nginx 直接失败。
数据库密码从不接收命令行明文，只从环境变量读取；Oracle 管理员密码同理。
注意：Windows 版 nginx 的 reload/stop 信号会广播到本机所有 nginx 实例，多实例机器请在确认时知悉。

.EXAMPLE
.\start-deploy.ps1 -WhatIf
.EXAMPLE
$env:HD_REPORT_CENTER_DB_PASSWORD='***'; .\start-deploy.ps1 -DbType SqlServer
.EXAMPLE
$env:HD_REPORT_CENTER_DB_PASSWORD='***'; .\start-deploy.ps1 -Yes -NginxPrefix C:\nginx -DbType SqlServer
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    # 后端 IIS 站点端口，nginx 的 /api 反代目标端口与之保持一致。
    [ValidateRange(1, 65535)]
    [int]$BackendPort = 5006,

    # nginx 监听端口：用户浏览器访问的前端入口；与机器上已有站点冲突时换端口。
    [ValidateRange(1, 65535)]
    [int]$NginxListenPort = 80,

    # nginx server_name，默认 '_' 占位（接收未被其他 server 匹配的 Host）；多域名用空格分隔传入。
    [ValidatePattern('^[A-Za-z0-9.\-*_]+( [A-Za-z0-9.\-*_]+)*$')]
    [string]$ServerName = '_',

    # 主库类型：SqlServer / Oracle / MySql；初始化脚本按类型自动选择建库或建 schema 用户。
    [ValidateSet('SqlServer', 'Oracle', 'MySql')]
    [string]$DbType = 'SqlServer',

    # SqlServer/MySql 数据库地址与端口；SqlServer 常规 1433，MySql 常规 3306。
    [string]$DbServer = '188.188.2.5',
    [ValidateRange(1, 65535)]
    [int]$DbPort = 1433,
    [string]$DbName = 'hd_report_center',
    [string]$DbUser = 'hdhis',

    # DbType=Oracle 专用：监听主机、端口、服务名、DBA 管理账号与新建 schema 用户。
    [string]$OracleHostName,
    [ValidateRange(1, 65535)]
    [int]$OraclePort = 1521,
    [string]$ServiceName,
    [string]$OracleAdminUser,
    [string]$OracleNewUser = 'HD_REPORT_CENTER',

    # nginx 安装根目录（含 nginx.exe 与 conf\nginx.conf）；不提供时自动检测，交互模式下检测不到会询问。
    [string]$NginxPrefix,

    # 无人值守：全部采用检测值与默认值，跳过所有交互确认；检测不到 nginx 时直接失败。
    [switch]$Yes,

    # 跳过数据库初始化；仅在目标库已完成初始化且只想更新应用时使用。
    [switch]$SkipDatabaseInit,

    # 跳过 nginx 环节：只部署 IIS 后端，不动前端反代。
    [switch]$SkipNginx,

    # 把当前进程的 HD_REPORT_CENTER_DB_* 环境变量持久化为机器级变量，避免重启后 IIS 读不到密码。
    [switch]$PersistDbEnvironmentToMachine,

    # 在后端 web.config 打开 ANCM stdout 日志（.\logs\stdout），仅排障时开启。
    [switch]$EnableStdoutLog,

    # 在 Windows 防火墙放行 nginx 端口与后端端口（入站 TCP）。
    [switch]$OpenFirewallPorts,

    # 跳过 .NET 运行时与 ANCM 预检；仅在已确认目标机装好 Hosting Bundle 时使用。
    [switch]$SkipRuntimeChecks,

    # 跳过包内运行时预检安装（Install-DeployRuntime.ps1 的检测→缺则装）；仅确认目标机环境已齐备时使用。
    [switch]$SkipRuntimeInstall
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 部署包根目录：本脚本在打包时被复制到包根（start-deploy.ps1），scripts 与 dist 都是其直接子目录。
$packageRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
$physicalRoot = Join-Path $packageRoot 'dist\report-center'
$deployScript = Join-Path $packageRoot 'scripts\deploy\Deploy-ReportCenterIis.ps1'
$nginxConfigScript = Join-Path $packageRoot 'scripts\deploy\New-ReportCenterNginxConfig.ps1'
$runtimeInstallScript = Join-Path $packageRoot 'scripts\deploy\Install-DeployRuntime.ps1'

# 输出提示并按回车接受默认值；-Yes 无人值守模式下不再询问，直接采用已定值。
function Read-InteractiveDefault {
    param(
        [Parameter(Mandatory)][string]$Prompt,
        [Parameter(Mandatory)][AllowEmptyString()][string]$Default
    )

    if ($Yes) {
        return $Default
    }

    # 回车（空输入）返回默认值；用户输入非空时原样返回，首尾空白剔除。
    $suffix = if ([string]::IsNullOrEmpty($Default)) { '' } else { " [$Default]" }
    $input_ = (Read-Host "$prompt$suffix").Trim()
    if ([string]::IsNullOrEmpty($input_)) {
        return $Default
    }

    return $input_
}

# 输出确认提示（默认同意，输入 n 拒绝）；-Yes 无人值守模式恒同意。
function Confirm-InteractiveStep {
    param([Parameter(Mandatory)][string]$Prompt)

    if ($Yes) {
        return $true
    }

    $answer = (Read-Host "$prompt [Y/n]").Trim()
    return ($answer -eq '' -or $answer -ieq 'y' -or $answer -ieq 'yes')
}

# 校验当前会话具备管理员权限；IIS 站点、防火墙与 nginx 端口变更都依赖管理员令牌。
function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '一键部署需要管理员权限，请用“以管理员身份运行”的 PowerShell 执行 start-deploy.ps1。'
    }
}

# 预检数据库密码环境变量：初始化必须的凭据只允许来自环境变量，缺失时在改动任何东西之前直接失败。
function Assert-DatabaseCredentialReady {
    if ($SkipDatabaseInit) {
        return
    }

    if ([string]::IsNullOrWhiteSpace($env:HD_REPORT_CENTER_DB_PASSWORD)) {
        throw '未设置环境变量 HD_REPORT_CENTER_DB_PASSWORD，数据库初始化拒绝继续。请先执行：$env:HD_REPORT_CENTER_DB_PASSWORD=<密码>'
    }

    # Oracle 还需要 DBA 管理员密码来建 schema 用户；缺失时提前给出完整指引。
    if ($DbType -eq 'Oracle' -and [string]::IsNullOrWhiteSpace($env:HD_REPORT_CENTER_ORACLE_ADMIN_PASSWORD)) {
        throw '未设置环境变量 HD_REPORT_CENTER_ORACLE_ADMIN_PASSWORD，Oracle 建 schema 用户无法继续。'
    }
}

# 包内运行时预检（离线首装核心环节）：调用 Install-DeployRuntime.ps1 按 NDP48→VC++→.NET 8 Hosting→
# SQL Express→nginx 顺序“检测→缺则从包内 runtime\ 静默安装”，返回解压/检测到的 nginx 目录作为
# 后续 -NginxPrefix 默认值（目标机完全离线、无现网 nginx 时包内自带的 nginx 即开即用）。
# -SkipDatabaseInit 场景同步跳过 SQL Server 安装环节（不会初始化本机库，装了也无用）。
function Invoke-RuntimePreparation {
    if ($SkipRuntimeInstall) {
        Write-Host '==> 跳过包内运行时预检安装（-SkipRuntimeInstall）。' -ForegroundColor DarkGray
        return ''
    }
    if (-not (Test-Path -LiteralPath $runtimeInstallScript -PathType Leaf)) {
        # 旧包或 -SkipRuntime 打包没有安装器脚本：降级为提示不阻断（Deploy 自身的运行时预检仍会兜底）。
        Write-Host "==> 包内未找到运行时安装器（$runtimeInstallScript），跳过运行时预检安装。" -ForegroundColor Yellow
        return ''
    }

    # 组装透传参数：runtime 目录锚定包内；WhatIf 干跑只做只读检测不实施安装。
    $runtimeParameters = @{
        RuntimeDirectory = (Join-Path $packageRoot 'runtime')
    }
    if ($SkipDatabaseInit) {
        $runtimeParameters['SkipSqlServer'] = $true
    }
    if ($WhatIfPreference) {
        $runtimeParameters['WhatIf'] = $true
    }

    # 捕获子脚本返回的结果对象（组件状态清单 + NginxPrefix）；Write-Host 日志直接落控制台不被捕获。
    $runtimeResult = & $runtimeInstallScript @runtimeParameters
    # 同部署链其他环节：.ps1 调用不产生 $LASTEXITCODE，用恒有定义的 $? 判定子脚本成败。
    if (-not $?) {
        throw "Install-DeployRuntime.ps1 执行失败。"
    }

    # 子脚本结果携带 NginxPrefix（现网检测命中或包内解压目录）；取到非空值时作为默认 nginx 目录返回。
    if ($null -ne $runtimeResult -and -not [string]::IsNullOrWhiteSpace([string]$runtimeResult.NginxPrefix)) {
        return [string]$runtimeResult.NginxPrefix
    }
    return ''
}

# 组装并调用包内 Deploy-ReportCenterIis.ps1：显式锚定包内物理路径，前端 IIS 站点恒跳过。
function Invoke-IisDeployment {
    # 参数组合校验：Oracle 初始化的三个必填项在这里提前拦下，避免到 Deploy 深处才报错。
    if (-not $SkipDatabaseInit -and $DbType -eq 'Oracle') {
        $requiredOracleParameters = @(
            @{ Name = 'OracleHostName'; Value = $OracleHostName },
            @{ Name = 'ServiceName'; Value = $ServiceName },
            @{ Name = 'OracleAdminUser'; Value = $OracleAdminUser }
        )
        foreach ($requiredParameter in $requiredOracleParameters) {
            if ([string]::IsNullOrWhiteSpace($requiredParameter.Value)) {
                throw "DbType=Oracle 时启动脚本必须提供 -$($requiredParameter.Name) 参数。"
            }
        }
    }

    # 组装透传参数：物理路径显式指向包内 dist\report-center，脚本被挪动或重命名也不依赖推导。
    $deployParameters = @{
        PhysicalRoot     = $physicalRoot
        BackendPort      = $BackendPort
        DbType           = $DbType
        SkipFrontendSite = $true
    }
    if (-not $SkipDatabaseInit) {
        $deployParameters['RunDatabaseInit'] = $true
        $deployParameters['DbServer'] = $DbServer
        $deployParameters['DbPort'] = $DbPort
        $deployParameters['DbName'] = $DbName
        $deployParameters['DbUser'] = $DbUser
        if ($DbType -eq 'Oracle') {
            $deployParameters['OracleHostName'] = $OracleHostName
            $deployParameters['OraclePort'] = $OraclePort
            $deployParameters['ServiceName'] = $ServiceName
            $deployParameters['OracleAdminUser'] = $OracleAdminUser
            $deployParameters['OracleNewUser'] = $OracleNewUser
        }
    }
    if ($PersistDbEnvironmentToMachine) {
        $deployParameters['PersistDbEnvironmentToMachine'] = $true
    }
    if ($EnableStdoutLog) {
        $deployParameters['EnableStdoutLog'] = $true
    }
    if ($SkipRuntimeChecks) {
        $deployParameters['SkipRuntimeChecks'] = $true
    }
    # WhatIf 干跑逐级传递：让 Deploy 脚本也只打印计划不做实际变更。
    if ($WhatIfPreference) {
        $deployParameters['WhatIf'] = $true
    }

    # .ps1 调用不会设置 $LASTEXITCODE（只有原生 exe 或子脚本显式 exit 会设置），StrictMode 下引用未定义
    # 变量会抛“检索不到变量”；改用恒有定义的 $? 判定子脚本成败（内部报错或非零 exit 都会让它变 False）。
    & $deployScript @deployParameters
    if (-not $?) {
        throw "Deploy-ReportCenterIis.ps1 执行失败。"
    }
}

# 扫描本机 PATH 与常见安装位置中的 nginx，返回第一个命中的安装根目录；都没有时返回 null。
function Find-NginxInstallDirectory {
    # 形态一：PATH 中直接可用的 nginx.exe（安装时配置过 PATH 的机器）。
    $pathCommand = Get-Command 'nginx.exe' -ErrorAction SilentlyContinue
    if ($null -ne $pathCommand) {
        return Split-Path -Parent $pathCommand.Source
    }

    # 形态二：常见安装目录逐一探测，覆盖盘符根目录与 tools 约定目录的典型装机习惯。
    $candidateDirectories = @(
        (Join-Path $env:SystemDrive 'nginx'),
        'D:\nginx',
        (Join-Path $env:SystemDrive 'tools\nginx'),
        (Join-Path $env:ProgramFiles 'nginx'),
        (Join-Path $env:SystemDrive 'nginx-1.28.0')
    )
    foreach ($candidate in $candidateDirectories) {
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            continue
        }
        if (Test-Path -LiteralPath (Join-Path $candidate 'nginx.exe') -PathType Leaf) {
            return $candidate
        }
    }

    return $null
}

# 校验一个候选目录是否为可用的 nginx 安装根：nginx.exe 与主配置文件都必须真实存在。
function Test-NginxInstallDirectory {
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][string]$MainConfig
    )

    return ((Test-Path -LiteralPath (Join-Path $Directory 'nginx.exe') -PathType Leaf) -and
        (Test-Path -LiteralPath $MainConfig -PathType Leaf))
}

# 定位 nginx 安装信息：参数 > 自动检测 > 交互询问；返回安装根、可执行文件、主配置与配置目录。
function Resolve-NginxInstall {
    # 入口一：调用方显式指定安装根，主配置按默认 conf\nginx.conf 推导并校验存在。
    if (-not [string]::IsNullOrWhiteSpace($NginxPrefix)) {
        $explicitPrefix = [System.IO.Path]::GetFullPath($NginxPrefix)
        $explicitMainConfig = Join-Path $explicitPrefix 'conf\nginx.conf'
        if (-not (Test-NginxInstallDirectory -Directory $explicitPrefix -MainConfig $explicitMainConfig)) {
            throw "指定的 nginx 目录不完整（缺 nginx.exe 或 conf\nginx.conf）：$explicitPrefix"
        }
        return [pscustomobject]@{
            Prefix    = $explicitPrefix
            ExePath   = (Join-Path $explicitPrefix 'nginx.exe')
            MainConfig = $explicitMainConfig
        }
    }

    # 入口二：自动检测。检测结果在交互模式下经用户确认，无人值守模式直接采用。
    $detected = Find-NginxInstallDirectory
    if ($null -ne $detected) {
        $confirmedPrefix = [System.IO.Path]::GetFullPath((Read-InteractiveDefault -Prompt '检测到 nginx 安装目录，回车确认或输入其他路径' -Default $detected))
        $confirmedMainConfig = Join-Path $confirmedPrefix 'conf\nginx.conf'
        if (-not (Test-NginxInstallDirectory -Directory $confirmedPrefix -MainConfig $confirmedMainConfig)) {
            throw "nginx 目录不完整（缺 nginx.exe 或 conf\nginx.conf）：$confirmedPrefix"
        }
        return [pscustomobject]@{
            Prefix    = $confirmedPrefix
            ExePath   = (Join-Path $confirmedPrefix 'nginx.exe')
            MainConfig = $confirmedMainConfig
        }
    }

    # 入口三：检测不到，无人值守模式直接失败；交互模式要求用户输入安装根。
    if ($Yes) {
        throw '未检测到 nginx 安装目录；无人值守模式请用 -NginxPrefix 显式指定。'
    }

    $manualPrefix = ''
    while ($true) {
        $manualPrefix = [System.IO.Path]::GetFullPath((Read-Host '未检测到 nginx，请输入 nginx 安装根目录（含 nginx.exe），或输入 q 退出'))
        if ($manualPrefix -ieq 'q') {
            throw '用户取消：未提供 nginx 安装目录。'
        }

        $manualMainConfig = Join-Path $manualPrefix 'conf\nginx.conf'
        if (Test-NginxInstallDirectory -Directory $manualPrefix -MainConfig $manualMainConfig) {
            break
        }
        Write-Host "该目录不完整（需含 nginx.exe 与 conf\nginx.conf）：$manualPrefix，请重试。" -ForegroundColor Yellow
    }

    return [pscustomobject]@{
        Prefix    = $manualPrefix
        ExePath   = (Join-Path $manualPrefix 'nginx.exe')
        MainConfig = (Join-Path $manualPrefix 'conf\nginx.conf')
    }
}

# 判断本机是否有 nginx 进程在运行：Windows 版 -s reload 信号会广播到所有实例，运行判定只做存在性判断。
function Test-NginxProcessRunning {
    return @((Get-Process -Name 'nginx' -ErrorAction SilentlyContinue)).Count -gt 0
}

# 渲染报表中心 server 块到 nginx 主配置同目录：文件名固定 hd-report-center.conf，重复部署时整文件覆盖。
function Set-NginxServerConf {
    param(
        [Parameter(Mandatory)][string]$MainConfigPath,
        [Parameter(Mandatory)][string]$FrontendRoot
    )

    # 输出目录取主配置所在目录：nginx 的 include 相对路径基于主配置目录（conf_prefix），两者必须同目录。
    $confDirectory = Split-Path -Parent $MainConfigPath
    $serverConfPath = Join-Path $confDirectory 'hd-report-center.conf'

    $configArguments = @(
        '-ListenPort', [string]$NginxListenPort,
        '-ServerName', $ServerName,
        '-FrontendRoot', $FrontendRoot,
        '-BackendHost', '127.0.0.1',
        '-BackendPort', [string]$BackendPort,
        '-OutputPath', $serverConfPath
    )
    # 同上：.ps1 调用不产生 $LASTEXITCODE，用 $? 判定成败。
    & $nginxConfigScript @configArguments
    if (-not $?) {
        throw "New-ReportCenterNginxConfig.ps1 执行失败。"
    }

    return $serverConfPath
}

# 在主 nginx.conf 的 http{} 中追加 include 行：字节级插入保证原文件其余内容（含编码）零改动；已存在时幂等跳过。
function Add-NginxIncludeLine {
    param(
        [Parameter(Mandatory)][string]$MainConfigPath,
        [Parameter(Mandatory)][string]$BackupPath
    )

    # 阶段一：以 ISO-8859-1 单字节解码读取（字节↔字符一一对应，无损），用于定位 http{ 块与幂等检测。
    $latin1 = [System.Text.Encoding]::GetEncoding(28591)
    $bytes = [System.IO.File]::ReadAllBytes($MainConfigPath)
    $text = $latin1.GetString($bytes)

    # 幂等：已引用本配置的机器重复执行时直接跳过，不重复追加也不重复备份。
    if ($text.Contains('hd-report-center.conf')) {
        Write-Host '==> 主配置已包含 hd-report-center.conf 的 include，跳过修改。' -ForegroundColor DarkGray
        return $false
    }

    # 阶段二：定位第一个 http { 块；找不到说明主配置结构异常，拒绝盲改并交人工处理。
    $httpBlock = [regex]::Match($text, '(?m)^[ \t]*http[ \t]*\{')
    if (-not $httpBlock.Success) {
        throw "主配置中未找到 http { 块，无法自动追加 include，请人工检查：$MainConfigPath"
    }

    # 阶段三：备份原文件（带时间戳防覆盖历史备份），随后按原文件换行风格插入 ASCII 注释与 include 行。
    Copy-Item -LiteralPath $MainConfigPath -Destination $BackupPath -Force
    $newline = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
    $insertText = $newline +
        '    # hd-report-center: managed by deploy script (frontend static + /api proxy).' + $newline +
        '    # remove the include line below to uninstall the report center frontend.' + $newline +
        '    include hd-report-center.conf;'
    $insertBytes = $latin1.GetBytes($insertText)
    $insertPosition = $httpBlock.Index + $httpBlock.Length

    # 阶段四：字节级拼接写回（前段原字节 + 插入段 + 后段原字节），原文件除插入点外逐字节不变。
    $newLength = $bytes.Length + $insertBytes.Length
    $newBytes = [System.Byte[]]::new($newLength)
    [Array]::Copy($bytes, 0, $newBytes, 0, $insertPosition)
    [Array]::Copy($insertBytes, 0, $newBytes, $insertPosition, $insertBytes.Length)
    [Array]::Copy($bytes, $insertPosition, $newBytes, $insertPosition + $insertBytes.Length, $bytes.Length - $insertPosition)
    [System.IO.File]::WriteAllBytes($MainConfigPath, $newBytes)

    Write-Host "==> 已在 http{} 中追加 include（原文件备份：$BackupPath）" -ForegroundColor DarkGray
    return $true
}

# 轮询探测 nginx 端口是否已可建立 TCP 连接：启动/重载后握手失败重试，全部失败时回读错误日志辅助定位。
function Test-NginxPortReady {
    param(
        [Parameter(Mandatory)][int]$Port,
        [Parameter(Mandatory)][string]$ErrorLogPath
    )

    # 阶段一：轮询 TCP 握手，最多 20 次 × 500ms，覆盖 reload 热加载的常规耗时。
    for ($attempt = 1; $attempt -le 20; $attempt++) {
        $client = [System.Net.Sockets.TcpClient]::new()
        try {
            $connectTask = $client.ConnectAsync('127.0.0.1', $Port)
            if ($connectTask.Wait(1000) -and $client.Connected) {
                return $true
            }
        }
        catch {
            # 端口尚未监听属于预期路径，继续下一轮重试。
        }
        finally {
            $client.Dispose()
        }
        Start-Sleep -Milliseconds 500
    }

    # 阶段二：端口始终不通时输出 nginx 错误日志尾部，让端口占用、配置错误等现场直接可见。
    if (Test-Path -LiteralPath $ErrorLogPath -PathType Leaf) {
        Write-Host '---- nginx error.log 尾部 ----' -ForegroundColor Yellow
        Get-Content -LiteralPath $ErrorLogPath -Tail 20 | ForEach-Object { Write-Host $_ }
    }

    return $false
}

# 把主配置恢复到备份版本：nginx -t 校验失败时自动回滚，保证机器原有配置分毫未损。
function Restore-NginxMainConfig {
    param(
        [Parameter(Mandatory)][string]$MainConfigPath,
        [Parameter(Mandatory)][string]$BackupPath
    )

    Copy-Item -LiteralPath $BackupPath -Destination $MainConfigPath -Force
    Write-Host "==> 已回滚主配置到备份：$BackupPath" -ForegroundColor Yellow
}

# nginx 环节编排：定位安装 -> 渲染 server 配置 -> 追加 include（备份+幂等）-> -t 验证（失败回滚）-> reload/启动 -> 探活。
function Invoke-NginxDeployment {
    # WhatIf 干跑只打印计划：不定位修改、不渲染文件、不碰进程。
    if ($WhatIfPreference) {
        Write-Host "[WhatIf] 将检测 nginx 并写入 hd-report-center.conf（监听 $NginxListenPort，前端静态 + /api 反代到 127.0.0.1:$BackendPort），在 http{} 追加 include 后 reload。" -ForegroundColor Yellow
        return
    }

    # 阶段一：定位 nginx 安装（交互模式下含目录确认/输入）；前端根目录指向包内 frontend。
    Write-Host '==> 定位 nginx 安装' -ForegroundColor Cyan
    $nginx = Resolve-NginxInstall
    $frontendRoot = Join-Path $physicalRoot 'frontend'

    # 阶段二：渲染 server 块配置；该文件由部署脚本独占管理，重复部署整文件覆盖安全。
    $serverConfPath = Set-NginxServerConf -MainConfigPath $nginx.MainConfig -FrontendRoot $frontendRoot
    Write-Host ''
    Write-Host '即将写入的 nginx 配置要点：' -ForegroundColor Cyan
    Write-Host ("  server 配置文件：{0}" -f $serverConfPath)
    Write-Host ("  监听端口/域名   ：{0} / {1}" -f $NginxListenPort, $ServerName)
    Write-Host ("  前端静态根目录  ：{0}" -f $frontendRoot)
    Write-Host ("  /api 反代目标   ：http://127.0.0.1:{0}" -f $BackendPort)
    if (-not (Confirm-InteractiveStep -Prompt '确认写入 server 配置文件？')) {
        throw '用户取消：server 配置未写入，nginx 环节终止。'
    }

    # 阶段三：主配置追加 include（自动备份 + 幂等）；备份文件名带时间戳，不覆盖历史备份。
    $backupPath = "$($nginx.MainConfig).bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    if (Confirm-InteractiveStep -Prompt "确认修改主配置 $($nginx.MainConfig)（自动备份）？") {
        $includeAdded = Add-NginxIncludeLine -MainConfigPath $nginx.MainConfig -BackupPath $backupPath
    }
    else {
        throw '用户取消：主配置未修改，nginx 环节终止。'
    }

    # 阶段四：nginx -t 语法验证；失败自动回滚主配置并终止，绝不带着坏配置 reload。
    Push-Location $nginx.Prefix
    try {
        & $nginx.ExePath -t 2>&1 | ForEach-Object { Write-Host $_ }
        if ($LASTEXITCODE -ne 0) {
            if ($includeAdded) {
                Restore-NginxMainConfig -MainConfigPath $nginx.MainConfig -BackupPath $backupPath
            }
            throw 'nginx -t 校验失败，已回滚主配置；请检查端口占用或 server 配置渲染结果。'
        }
    }
    finally {
        Pop-Location
    }

    # 阶段五：reload 或启动。Windows 版信号广播到全部 nginx 实例，确认环节已提示；未运行则启动新进程。
    $wasRunning = Test-NginxProcessRunning
    $actionPrompt = if ($wasRunning) { 'nginx 正在运行，确认 reload 热加载（Windows 版信号会影响本机全部 nginx 实例）？' } else { 'nginx 未运行，确认启动？' }
    if (-not (Confirm-InteractiveStep -Prompt $actionPrompt)) {
        Write-Host '==> 已跳过 reload/启动；配置已就位，可稍后手动 nginx -s reload。' -ForegroundColor Yellow
        return
    }

    Push-Location $nginx.Prefix
    try {
        if ($wasRunning) {
            & $nginx.ExePath -s reload
            if ($LASTEXITCODE -ne 0) {
                throw 'nginx reload 失败，请查看 logs\error.log。'
            }
        }
        else {
            Start-Process -FilePath $nginx.ExePath -WorkingDirectory $nginx.Prefix -WindowStyle Hidden | Out-Null
        }
    }
    finally {
        Pop-Location
    }

    # 阶段六：探活确认端口可用；不通则抛错终止，避免摘要里报一个访问不了的地址。
    $errorLogPath = Join-Path $nginx.Prefix 'logs\error.log'
    if (-not (Test-NginxPortReady -Port $NginxListenPort -ErrorLogPath $errorLogPath)) {
        throw "nginx 端口 $NginxListenPort 启动后不可达，请确认端口未被占用（可用 -NginxListenPort 换端口）。"
    }

    Write-Host "==> nginx 就绪：http://127.0.0.1:$NginxListenPort" -ForegroundColor Green
    return $nginx
}

# 可选放行防火墙：按固定规则名先删后加实现幂等，nginx 端口与后端端口各一条入站 TCP 规则。
function Set-DeployFirewallRules {
    # WhatIf 只打印计划；未开启开关时本函数不会被调用。
    if ($WhatIfPreference) {
        Write-Host "[WhatIf] 将放行防火墙入站 TCP 端口：$NginxListenPort、$BackendPort" -ForegroundColor Yellow
        return
    }

    $rules = @(
        @{ Name = "hd-report-center-nginx-$NginxListenPort"; Port = $NginxListenPort },
        @{ Name = "hd-report-center-backend-$BackendPort"; Port = $BackendPort }
    )
    foreach ($rule in $rules) {
        # 先删后加：delete 对不存在的规则会输出提示但不影响本次部署，屏蔽其输出保持界面干净。
        netsh advfirewall firewall delete rule name="$($rule.Name)" | Out-Null
        netsh advfirewall firewall add rule name="$($rule.Name)" dir=in action=allow protocol=TCP localport=$($rule.Port) | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "防火墙放行端口 $($rule.Port) 失败，退出码 $LASTEXITCODE。"
        }
        Write-Host "==> 防火墙已放行 TCP $($rule.Port)（$($rule.Name)）" -ForegroundColor DarkGray
    }
}

# 输出部署完成摘要：前端入口、后端 API 地址与人工核对项，作为一键部署的最终交付凭证。
function Write-StartSummary {
    param([Parameter(Mandatory)][object]$NginxInstall)

    Write-Host ''
    Write-Host '================ 报表中心部署摘要 ================' -ForegroundColor Green
    Write-Host ("前端入口（nginx）  http://<本机IP>:$NginxListenPort   （nginx：$($NginxInstall.Prefix)）")
    if (-not $SkipNginx) {
        Write-Host ("后端 API（IIS）    http://127.0.0.1:$BackendPort/api  （经 nginx /api 反代对外）")
    }
    else {
        Write-Host ("后端 API（IIS）    http://<本机IP>:$BackendPort/api")
    }
    Write-Host ("数据库（$DbType）        $DbServer`:$DbPort/$DbName")
    Write-Host '核对项：浏览器打开前端首页；登录页正常出验证码说明后端连通；如未持久化环境变量，服务器重启后需重新设置 HD_REPORT_CENTER_DB_PASSWORD。'
}

# 主流程：权限与凭据预检 -> IIS 后端部署与数据库初始化 -> 现有 nginx 挂载前端 -> 可选防火墙 -> 摘要。
function Invoke-StartDeploy {
    Write-Host '================ 报表中心一键部署开始 ================' -ForegroundColor Cyan
    Write-Host ("部署包位置：$packageRoot")
    if (-not $Yes) {
        Write-Host '交互模式：每个关键动作都会提示确认（回车接受默认值）；自动化场景请加 -Yes。'
    }

    # 阶段一：只读预检，任何缺失都在改动系统前失败。
    Assert-Administrator
    Assert-DatabaseCredentialReady

    # 阶段一点五：包内运行时预检与静默安装（NDP48/VC++/.NET 8 Hosting/SQL Express/nginx，缺则装）；
    # 返回的 nginx 目录仅在未显式指定 -NginxPrefix 时作为默认值，保证显式参数优先。
    $runtimeNginxPrefix = Invoke-RuntimePreparation
    if ([string]::IsNullOrWhiteSpace($NginxPrefix) -and -not [string]::IsNullOrWhiteSpace($runtimeNginxPrefix)) {
        $NginxPrefix = $runtimeNginxPrefix
        Write-Host "==> 运行时预检提供 nginx 目录默认值：$NginxPrefix" -ForegroundColor DarkGray
    }

    # 阶段二：IIS 后端站点与数据库自动初始化（三库按 -DbType 分派）。
    Write-Host "==> 部署后端 IIS 站点（端口 $BackendPort，前端站点跳过由 nginx 托管）" -ForegroundColor Cyan
    Invoke-IisDeployment

    # 阶段三：挂载前端到机器现有 nginx（备份原配置，失败自动回滚）；-SkipNginx 或 WhatIf 时为空。
    $nginxInstall = $null
    if ($SkipNginx) {
        Write-Host '==> 跳过 nginx（-SkipNginx）。' -ForegroundColor DarkGray
    }
    else {
        $nginxInstall = Invoke-NginxDeployment
    }

    # 阶段四：可选防火墙放行。
    if ($OpenFirewallPorts) {
        Set-DeployFirewallRules
    }

    # 阶段五：输出访问摘要；nginx 被跳过或干跑时用占位标识。
    $summaryNginx = if ($null -ne $nginxInstall) { $nginxInstall } else { [pscustomobject]@{ Prefix = '（未启用或干跑预览）' } }
    Write-StartSummary -NginxInstall $summaryNginx
}

Invoke-StartDeploy
