<#
.SYNOPSIS
生成报表中心一体化部署包：发布前后端产物、组装包结构并压缩为 zip；包内自带目标机全套运行时（完全离线可用）。

.DESCRIPTION
打包脚本在开发机执行，产物是一个可直接拷贝到目标服务器的 zip 包，包内结构为：

  hd-report-center-deploy-<时间戳>.zip
    ├── install-runtime.bat                   目标机双击入口：运行时预检与静默安装（管理员自请求）
    ├── start-deploy.ps1                      目标机一键启动脚本（管理员运行）
    ├── README-DEPLOY.md                      部署说明（离线首装顺序、环境变量、三库参数示例）
    ├── dist\report-center\
    │     ├── backend\                        dotnet publish 后端产物
    │     └── frontend\                       vite build 前端产物
    ├── runtime\                              离线安装包（deploy\runtime 同构：SQL Express/.NET 8 Hosting/
    │                                         nginx/NDP48/VC++/SSMS + MANIFEST.md，目标机零外网依赖）
    └── scripts\
          ├── deploy\                         IIS 部署、运行时预检安装与 nginx 配置脚本、conf 模板
          └── database\                       数据库初始化脚本（三库）

包内 scripts 与 dist 的相对关系与仓库一致，Deploy-ReportCenterIis.ps1 的仓库根推导
在包内依然成立，因此目标机上无需任何脚本改动即可执行。
runtime\ 由开发机先执行 scripts/deploy/Update-DeployRuntime.ps1 生成（二进制 gitignored，不入库）；
缺失时默认报错并提示先跑下载助手，-SkipRuntime 用于纯代码变更的快速小包。
目标机 nginx 优先复用现网安装；包内也自带 nginx zip，运行时预检找不到现网 nginx 时解压到 D:\his_med\nginx。

.EXAMPLE
pwsh -File ./scripts/deploy/New-ReportCenterDeployPackage.ps1
.EXAMPLE
pwsh -File ./scripts/deploy/New-ReportCenterDeployPackage.ps1 -SkipBackend -SkipFrontend
#>
[CmdletBinding()]
param(
    # 编译配置，默认 Release；透传给 Publish-ReportCenter.ps1。
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    # 统一发布产物根目录，默认仓库 dist\report-center；打包后复制进部署包。
    [string]$OutputRoot,

    # 跳过后端发布，复用现有 backend 产物；用于仅前端改版的快速打包。
    [switch]$SkipBackend,

    # 跳过前端构建，复用现有 frontend 产物；用于仅服务端变更的快速打包。
    [switch]$SkipFrontend,

    # 跳过前端依赖安装；构建机 node_modules 已就绪时节省时间。
    [switch]$SkipDependencyInstall,

    # 跳过 runtime 离线安装包组装；仅纯代码变更的小包使用，目标机需自备运行环境。
    [switch]$SkipRuntime,

    # runtime 素材目录（Update-DeployRuntime.ps1 的下载输出），默认仓库根 deploy\runtime。
    [string]$RuntimeSourceDirectory,

    # 部署包 zip 输出目录，默认仓库根 deploy\（已被 .gitignore 锚定忽略）。
    [string]$PackageOutputDirectory,

    # 组装临时目录，默认仓库 dist\package-staging；每次打包前会整目录重建。
    [string]$StagingRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot 'dist\report-center'
}
if ([string]::IsNullOrWhiteSpace($RuntimeSourceDirectory)) {
    $RuntimeSourceDirectory = Join-Path $repoRoot 'deploy\runtime'
}
if ([string]::IsNullOrWhiteSpace($PackageOutputDirectory)) {
    $PackageOutputDirectory = Join-Path $repoRoot 'deploy'
}
if ([string]::IsNullOrWhiteSpace($StagingRoot)) {
    $StagingRoot = Join-Path $repoRoot 'dist\package-staging'
}

$outputRootFull = [System.IO.Path]::GetFullPath($OutputRoot)
$stagingRootFull = [System.IO.Path]::GetFullPath($StagingRoot)
$packageOutputFull = [System.IO.Path]::GetFullPath($PackageOutputDirectory)

# 把源目录内容整体复制到目标目录：目标不存在时先创建，源不存在时抛出明确错误。
function Copy-DirectoryContent {
    param(
        [Parameter(Mandatory)][string]$SourceDirectory,
        [Parameter(Mandatory)][string]$TargetDirectory
    )

    # 源目录必须真实存在，缺产物要在组装前第一时间失败。
    if (-not (Test-Path -LiteralPath $SourceDirectory -PathType Container)) {
        throw "源目录不存在：$SourceDirectory"
    }

    New-Item -ItemType Directory -Path $TargetDirectory -Force | Out-Null
    Copy-Item -Path (Join-Path $SourceDirectory '*') -Destination $TargetDirectory -Recurse -Force
}

# 核对 staging 内前端产物的引用齐备性：解析 index.html 引用的 assets 资源并逐个确认真实存在，
# 与目标机安装器包完整性检查同口径。2026-11-17 实锤教训：staging 此前只查 index.html 存在，
# 平铺坏包（assets 子目录丢失）照样打进 1.5GB zip、运到现场才被 exe 自检拦下重运一轮——
# 断根必须在打包这一步完成，缺引用资源直接抛错终止打包。
function Assert-StagedFrontendAssets {
    param(
        [Parameter(Mandatory)][string]$StagedFrontendRoot
    )

    # 阶段一：入口页必须存在，缺页说明前端产物整体缺失。
    $indexPath = Join-Path $StagedFrontendRoot 'index.html'
    if (-not (Test-Path -LiteralPath $indexPath -PathType Leaf)) {
        throw "staging 内前端产物缺 index.html：$indexPath"
    }

    # 阶段二：提取引用并逐个核对。正则口径与安装器 DeploymentVerifier 一致（assets/ 下 js/css 两类，
    # 覆盖 vite/rolldown 命名），保证"打包能过 = 安装器自检能过"。
    $references = @(Select-String -LiteralPath $indexPath -Pattern 'assets/[A-Za-z0-9._\-]+\.(?:js|css)' -AllMatches |
        ForEach-Object { $_.Matches } | ForEach-Object { $_.Value } | Sort-Object -Unique)
    $missingReferences = @($references | Where-Object {
        -not (Test-Path -LiteralPath (Join-Path $StagedFrontendRoot ($_ -replace '/', '\')) -PathType Leaf)
    })
    if ($missingReferences.Count -gt 0) {
        throw ('staging 前端产物缺 index.html 引用的资源（疑似产物被压平，assets 目录不在位）：{0}。请重跑 Publish-ReportCenter.ps1 前端发布并确认 dist\report-center\frontend 结构后再打包。' -f ($missingReferences -join '；'))
    }
}

# 发布前后端产物：透传参数调用 Publish-ReportCenter.ps1；双跳过时只做产物齐备校验（纯重新组装场景）。
function Invoke-ReleasePublish {
    $publishScript = Join-Path $repoRoot 'scripts\deploy\Publish-ReportCenter.ps1'
    if (-not (Test-Path -LiteralPath $publishScript -PathType Leaf)) {
        throw "发布脚本缺失：$publishScript"
    }

    # 双跳过 = 复用现有产物仅重新组装，Publish 脚本自身拒绝双跳过，这里直接落到下方产物校验。
    if (-not ($SkipBackend -and $SkipFrontend)) {
        $publishParameters = @{
            Configuration = $Configuration
            OutputRoot    = $outputRootFull
        }
        if ($SkipBackend) {
            $publishParameters['SkipBackend'] = $true
        }
        if ($SkipFrontend) {
            $publishParameters['SkipFrontend'] = $true
        }
        if ($SkipDependencyInstall) {
            $publishParameters['SkipDependencyInstall'] = $true
        }

        Write-Host '==> 发布前后端产物（Publish-ReportCenter.ps1）' -ForegroundColor Cyan
        & $publishScript @publishParameters
        # .ps1 调用不设置 $LASTEXITCODE，用 $? 判定成败（StrictMode 下引用未定义变量会抛错）。
        if (-not $?) {
            throw "Publish-ReportCenter.ps1 执行失败。"
        }
    }
    else {
        Write-Host '==> 跳过发布，复用现有产物仅重新组装（-SkipBackend -SkipFrontend）。' -ForegroundColor DarkGray
    }

    # 组装前产物齐备性校验：入口 dll 与 index.html 是包能否独立部署的最低要求。
    $backendDll = Join-Path $outputRootFull 'backend\Admin.NET.Web.Entry.dll'
    if (-not (Test-Path -LiteralPath $backendDll -PathType Leaf)) {
        throw "后端产物缺失（Admin.NET.Web.Entry.dll）：请去掉 -SkipBackend 重新发布。"
    }
    $frontendIndex = Join-Path $outputRootFull 'frontend\index.html'
    if (-not (Test-Path -LiteralPath $frontendIndex -PathType Leaf)) {
        throw "前端产物缺失（index.html）：请去掉 -SkipFrontend 重新构建。"
    }
}

# 编译一键部署安装器（net48 WinForms）并把 exe 复制到包根：目标机双击即用，零额外运行时依赖。
function Invoke-InstallerBuild {
    $installerProject = Join-Path $repoRoot 'scripts\deploy\installer\hd-report-center-setup.csproj'
    if (-not (Test-Path -LiteralPath $installerProject -PathType Leaf)) {
        throw "安装器项目缺失：$installerProject"
    }

    Write-Host '==> 编译一键部署安装器（hd-report-center-setup.exe）' -ForegroundColor Cyan
    & dotnet build $installerProject -c Release --nologo -v minimal
    if ($LASTEXITCODE -ne 0) {
        throw "安装器编译失败，退出码 $LASTEXITCODE。"
    }

    # 编译产物定位：SDK 布局 bin\Release\net48\<exe>；缺失即视为编译中断，直接失败。
    $builtExe = Join-Path $repoRoot 'scripts\deploy\installer\bin\Release\net48\hd-report-center-setup.exe'
    if (-not (Test-Path -LiteralPath $builtExe -PathType Leaf)) {
        throw "编译产物未找到：$builtExe"
    }

    # exe 放包根（与 start-deploy.ps1 同级）：安装器按自身所在目录定位包内脚本与产物。
    Copy-Item -LiteralPath $builtExe -Destination (Join-Path $stagingRootFull 'hd-report-center-setup.exe') -Force
    Write-Host "==> 安装器已就位：$stagingRootFull\hd-report-center-setup.exe" -ForegroundColor DarkGray
}

# 生成包根 install-runtime.bat：目标机双击入口，自动请求管理员权限后调用包内运行时预检安装脚本。
# 内容保持纯 ASCII，避免批处理在中文代码页下解析非 ASCII 字符出错；pause 防止双击闪退看不到结论。
function Write-InstallRuntimeBat {
    param([Parameter(Mandatory)][string]$TargetPath)

    $batContent = @'
@echo off
rem hd-report-center offline runtime prerequisite installer.
rem Detects .NET Framework 4.8 / VC++ x64 / .NET 8 Hosting Bundle / SQL Server Express / nginx,
rem and silently installs the missing ones from the bundled runtime folder. No internet needed.
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting administrator elevation...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
pushd "%~dp0"
echo Running runtime prerequisite check and install...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\deploy\Install-DeployRuntime.ps1"
echo.
echo Runtime preparation finished. See the log above for per-component status.
echo If a component asked for a reboot, reboot the machine and run this again or continue deployment.
pause
popd
'@

    # ASCII 编码落盘（Default/ANSI 与 ASCII 在纯 ASCII 内容下等价，批处理解析无歧义）。
    [System.IO.File]::WriteAllText($TargetPath, $batContent.Replace("`r`n", "`r`n"), [System.Text.Encoding]::ASCII)
}

# 组装包内 runtime 目录：校验源目录与五个规范名安装包、MANIFEST 齐备后整体复制；
# 源缺失或关键文件缺失直接报错并指引先跑 Update-DeployRuntime.ps1，-SkipRuntime 可整体跳过。
function Invoke-RuntimeStaging {
    # -SkipRuntime：纯代码变更小包，目标机需自备运行环境，明确提示后果。
    if ($SkipRuntime) {
        Write-Host '==> 跳过 runtime 离线安装包组装（-SkipRuntime）：目标机需自备 .NET 8/SQL/nginx 等运行环境。' -ForegroundColor Yellow
        return
    }

    # 阶段一：源目录齐备性校验，任何缺失都在压缩前第一时间失败并给出补齐指引。
    $runtimeSourceFull = [System.IO.Path]::GetFullPath($RuntimeSourceDirectory)
    if (-not (Test-Path -LiteralPath $runtimeSourceFull -PathType Container)) {
        $missingMessage = ('runtime 素材目录不存在：{0}。请先在开发机执行 scripts/deploy/Update-DeployRuntime.ps1 下载离线安装包；纯代码变更可用 -SkipRuntime 打小包。' -f $runtimeSourceFull)
        throw $missingMessage
    }

    # 规范名清单：SQL/NDP48/VC++/SSMS 固定名；Hosting Bundle 与 nginx 版本号动态，按通配各允许恰好一个。
    $requiredExact = @('sqlserver-2016-express-x64.exe', 'ndp48-allos.exe', 'vc-redist.x64.exe', 'ssms-setup-chs.exe', 'MANIFEST.md')
    foreach ($fileName in $requiredExact) {
        if (-not (Test-Path -LiteralPath (Join-Path $runtimeSourceFull $fileName) -PathType Leaf)) {
            throw "runtime 素材缺失 $fileName：请先执行 scripts/deploy/Update-DeployRuntime.ps1 补齐后再打包。"
        }
    }
    foreach ($pattern in @('dotnet-hosting-8.0.*-win.exe', 'nginx-*.zip')) {
        $matches1 = @(Get-ChildItem -LiteralPath $runtimeSourceFull -Filter $pattern -File -ErrorAction SilentlyContinue)
        if ($matches1.Count -ne 1) {
            throw ("runtime 素材按 {0} 应恰好一个文件，实际 {1} 个：请检查 deploy\runtime 目录后重试。" -f $pattern, $matches1.Count)
        }
    }

    # 阶段二：整目录复制进包根 runtime\，与 Install-DeployRuntime.ps1 的查找约定一致。
    Write-Host '==> 组装部署包：复制 runtime 离线安装包（体积较大，请耐心等待）' -ForegroundColor Cyan
    $stagingRuntime = Join-Path $stagingRootFull 'runtime'
    Copy-DirectoryContent -SourceDirectory $runtimeSourceFull -TargetDirectory $stagingRuntime
}

# 生成部署包内的 README-DEPLOY.md：写清包内自带全套运行时、离线首装顺序、安装器前置条件与常见问题。
function Write-DeployReadme {
    param([Parameter(Mandatory)][string]$TargetPath)

    # 阶段一：组织 README 全文（离线首装顺序、安装器用法、三库脚本备选、nginx 接入说明与常见问题）；
    # 全程单引号 here-string，防止 $env: 示例命令被 PowerShell 插值吞掉。
    $readmeContent = @'
# hd-report-center 一体化部署包（完全离线可用）

包内自带目标机全套运行环境，普通 Windows Server 机器无需任何预装软件、无需外网即可部署：

| 包内内容 | 用途 |
| --- | --- |
| runtime\sqlserver-2016-express-x64.exe | SQL Server 2016 Express SP3（简体中文版，默认实例；装完即终态无需补丁） |
| runtime\dotnet-hosting-8.0.*-win.exe | .NET 8 ASP.NET Core Hosting Bundle（后端 IIS 站点运行时） |
| runtime\nginx-*.zip | nginx for Windows 稳定版（前端静态托管 + /api 反代） |
| runtime\ndp48-allos.exe | .NET Framework 4.8 离线安装器（Server 2016 默认仅 4.6.2，必须最先装） |
| runtime\vc-redist.x64.exe | VC++ 2015-2022 x64 运行库 |
| runtime\ssms-setup-chs.exe | SSMS 20.2.1 简体中文（可选图形管理工具，管理 SQL Server 数据库用） |
| runtime\MANIFEST.md | 上述离线包的版本/来源/SHA256 清单（安装前自动核对，防拷贝损坏） |
| install-runtime.bat | 双击入口：自动请求管理员权限，检测缺失组件并从 runtime\ 静默安装 |
| dist\report-center\ | 后端发布产物 + 前端构建产物 |
| hd-report-center-setup.exe | 一键部署安装器（net48 WinForms，调用 start-deploy.ps1） |
| scripts\ | 部署与数据库初始化脚本 |

唯一的前置要求：IIS 角色已启用（服务器管理器添加“Web 服务器(IIS)”角色，离线可装）。

## 首次部署建议顺序

1. **完整解压**本包到目标目录，例如 `D:\hd-report-center`（exe、start-deploy.ps1、dist、scripts、runtime 缺一不可，只拷 exe 单文件会被自检拦截）。
2. 在包根**双击 `install-runtime.bat`**（或用管理员 PowerShell 执行 `scripts\deploy\Install-DeployRuntime.ps1`）。它会逐项检测并静默安装缺失组件，输出形如 `[netfx48] 已安装/本次安装/跳过+原因` 的清单：
   - 本机无任何 SQL Server 实例时，需要先设置环境变量 `HD_REPORT_CENTER_DB_PASSWORD`（将作为 SA 密码）再运行；
   - 安装了 .NET Framework 4.8 或 SQL Server 后脚本会提示**建议重启一次**，重启后重跑一遍 install-runtime.bat 确认全部“已安装/复用”。
3. 启用 IIS 角色（如尚未启用），重启机器（首次安装 NDP48/SQL 后建议重启）。
4. 双击包根的 `hd-report-center-setup.exe` 按表单部署，或按下方方式二走命令行脚本。

## 关于 hd-report-center-setup.exe 的前置说明

安装器 exe 基于 .NET Framework 4.8 编译。Windows Server 2016 默认只有 .NET Framework 4.6.2，
**必须先通过 install-runtime.bat 装好 .NET Framework 4.8（并按提示重启），才能双击该 exe**；
否则双击会弹“找不到 .NET Framework 4.x”类错误。SQL Server setup 与 SSMS 同样依赖更高版本 .NET，顺序同理。
powershell 脚本链路（方式二）不受此限制——脚本本身由系统内置的 Windows PowerShell 5.1 执行。

## 方式一（推荐）：双击安装器

1. 完成上方“首次部署建议顺序”的第 1-3 步。
2. 双击 `hd-report-center-setup.exe`（自动请求管理员权限）。exe 启动即自检包目录完整性；窗体“环境检测”按钮可随时核查端口占用、IIS 既有站点、nginx 部署痕迹与数据库密码环境变量。
3. 在窗体里填写：库类型（默认 SqlServer）/地址/端口/库名/账号/密码、后端与 nginx 端口、nginx 安装目录（可点“检测”自动找，包内解压目录 `D:\his_med\nginx` 会被自动检测命中），点“开始部署”。
4. 日志实时显示进度；结束显示“部署完成”即按摘要核对访问地址。

## 方式二（备选）：命令行脚本

批量自动化或安装器不可用时，用管理员 PowerShell 在包根执行：

```powershell
$env:HD_REPORT_CENTER_DB_PASSWORD = '<主库密码>'
.\start-deploy.ps1 -DbType SqlServer -DbServer 127.0.0.1 -DbPort 1433 -DbName hd_report_center -DbUser sa
# 本机刚由包内装好 SQL Express 时 DbServer 填 127.0.0.1；先加 -WhatIf 可干跑预览
# Oracle 初始化另需 $env:HD_REPORT_CENTER_ORACLE_ADMIN_PASSWORD
```

start-deploy.ps1 会在部署前自动执行与 install-runtime.bat 相同的运行时预检（缺则装，`-SkipRuntimeInstall` 可跳过）。
常用开关：`-NginxPrefix`（nginx 目录）、`-NginxListenPort`、`-BackendPort`、`-SkipDatabaseInit`、
`-PersistDbEnvironmentToMachine`（密码持久化为机器级变量）、`-OpenFirewallPorts`、`-SkipNginx`、`-Yes`。

## SSMS 图形管理工具说明（可选）

- 包内 runtime\ssms-setup-chs.exe 为 SQL Server Management Studio 20.2.1 简体中文单文件安装器，install-runtime.bat 与 start-deploy.ps1 的运行时预检会一并静默安装（`-SkipSsms` 可跳过）。
- 用途：图形化管理本机 SQL Server（建库、查数据、备份还原）。装完在开始菜单搜索“SQL Server Management Studio 20”（或 SSMS）启动。
- SSMS 属可选工具：不装也完全不影响报表中心部署与运行；SSMS 21+ 不支持 Windows Server 2016 且离线安装只有 Visual Studio Installer --layout 目录方式，故包内锁定 20.2.1。

## SQL Server Express 说明（包内自装场景）

- SA 密码只来自环境变量 `HD_REPORT_CENTER_DB_PASSWORD`，需满足强密码策略（8-128 位、至少三类字符），安装前脚本会预检。
- 静默安装为默认实例 `MSSQLSERVER`、混合认证、TCP 1433、服务账户 NETWORK SERVICE、管理员 BUILTIN\Administrators。
- Express 版单库上限 10GB；机器上已有任何 SQL 实例时预检跳过安装并提示“复用现有实例”，在表单填现有连接参数即可。
- 建库链路走 ADO.NET 直连，不依赖 sqlcmd；包内安装默认附带 Conn（sqlcmd）便于离线排障。

## nginx 是怎么接入的（不改坏现有配置）

按 参数 -NginxPrefix > 自动检测（PATH 与常见目录，含 D:\his_med\nginx）> 交互询问 的顺序定位 nginx 安装目录，然后做两件小事，原配置只增不改：

1. 在 nginx 主配置同目录写入独立的 `hd-report-center.conf`（前端静态 + /api 反代），
   该文件由部署脚本独占管理，重复部署整文件覆盖，不碰任何其他 conf。
2. 在主配置 `nginx.conf` 的 http{} 中追加一行 `include hd-report-center.conf;`（带注释标记）。
   修改前自动备份为 `nginx.conf.bak-<时间戳>`；`nginx -t` 校验失败会自动回滚备份；
   已有该 include 时幂等跳过。卸载时删掉 include 行与 hd-report-center.conf 即可。

注意：Windows 版 nginx 的 reload/stop 信号会广播到本机全部 nginx 实例，多实例共存时请知悉。

## 部署结果

- 前端入口：`http://<服务器IP>:<nginx端口>`（nginx 静态托管）
- 后端 API：`http://<服务器IP>:<nginx端口>/api`（nginx 反代到 IIS 后端端口）
- 后端直连：`http://<服务器IP>:<后端端口>/api`

## 常见问题

- 双击 setup.exe 报“找不到 .NET Framework 4”：先跑 install-runtime.bat 装 NDP48 并重启（见前置说明）。
- 启动后 502.5：.NET 8 Hosting Bundle 未装或装后未 `iisreset`；install-runtime.bat 已自动处理，可手工 `iisreset`。
- install-runtime.bat 提示 SA 密码缺失：`$env:HD_REPORT_CENTER_DB_PASSWORD='<强密码>'` 后重跑；不装本机 SQL 则在 start-deploy.ps1 加 `-SkipDatabaseInit`。
- 未检测到 nginx：包内 nginx 已解压到 `D:\his_med\nginx` 时会被自动命中；安装器里也可点“浏览”手工指定。
- nginx 端口被占用：换 nginx 前端端口，或用 `netstat -ano | findstr :80` 找到占用进程。
- 数据库初始化失败：核对库类型与地址端口，确认账号有建库权限（SqlServer 本机实例用 sa）。
'@

    # 阶段二：以 UTF-8 落盘到包根；README 由目标机部署人员阅读（打包时统一转 UTF-8 with BOM 兼容 5.1 记事本）。
    Set-Content -LiteralPath $TargetPath -Value $readmeContent -Encoding UTF8
}

# 把包内全部 PowerShell 脚本与说明文档重写为 UTF-8 with BOM：Windows PowerShell 5.1 无 BOM 时按 ANSI
# 代码页读取，中文注释与字符串字面量会被毁成乱码并连带破坏语法解析，BOM 是 5.1 识别 UTF-8 的唯一信号。
function Convert-StagingScriptsToBomUtf8 {
    param([Parameter(Mandatory)][string]$StagingDirectory)

    $utf8WithBom = [System.Text.UTF8Encoding]::new($true)
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)

    # 只处理脚本与说明文本；产物目录内的二进制文件不参与重编码。
    $textFiles = @(Get-ChildItem -LiteralPath $StagingDirectory -Recurse -File |
        Where-Object { $_.Extension -in @('.ps1', '.md') })
    foreach ($file in $textFiles) {
        # 仓库脚本均为 UTF-8 无 BOM，读入后带 BOM 写回；原本已带 BOM 的文件重写结果不变，操作幂等。
        $content = [System.IO.File]::ReadAllText($file.FullName, $utf8NoBom)
        [System.IO.File]::WriteAllText($file.FullName, $content, $utf8WithBom)
    }

    Write-Host ("==> 包内 {0} 个脚本/说明文件已转为 UTF-8 with BOM（兼容 Windows PowerShell 5.1）。" -f $textFiles.Count) -ForegroundColor DarkGray
}

# 组装部署包 staging 目录：按“仓库同构”原则复制产物与脚本，并生成包根启动脚本与说明。
function Build-DeployStaging {
    # 阶段一：整目录重建 staging，避免上一次打包残留混入本包。
    if (Test-Path -LiteralPath $stagingRootFull) {
        Remove-Item -LiteralPath $stagingRootFull -Recurse -Force
    }
    New-Item -ItemType Directory -Path $stagingRootFull -Force | Out-Null

    # 阶段二：复制前后端产物，保持 dist\report-center 相对结构，目标机 Deploy 脚本默认路径即可命中。
    Write-Host '==> 组装部署包：复制前后端产物' -ForegroundColor Cyan
    $stagingDist = Join-Path $stagingRootFull 'dist\report-center'
    Copy-DirectoryContent -SourceDirectory (Join-Path $outputRootFull 'backend') -TargetDirectory (Join-Path $stagingDist 'backend')
    Copy-DirectoryContent -SourceDirectory (Join-Path $outputRootFull 'frontend') -TargetDirectory (Join-Path $stagingDist 'frontend')

    # 前端引用齐备性闸门：staged 产物缺 index.html 引用的 assets 资源时在此终止打包（说明见函数头）。
    Assert-StagedFrontendAssets -StagedFrontendRoot (Join-Path $stagingDist 'frontend')

    # 阶段三：复制目标机所需脚本；deploy 与 database 的相对位置与仓库一致，保证仓库根推导在包内成立。
    Write-Host '==> 组装部署包：复制部署与数据库脚本' -ForegroundColor Cyan
    $stagingScripts = Join-Path $stagingRootFull 'scripts'
    Copy-DirectoryContent -SourceDirectory (Join-Path $repoRoot 'scripts\deploy') -TargetDirectory (Join-Path $stagingScripts 'deploy')
    Copy-DirectoryContent -SourceDirectory (Join-Path $repoRoot 'scripts\database') -TargetDirectory (Join-Path $stagingScripts 'database')

    # 打包脚本自身只服务开发机，整目录复制后移除，避免随包分发导致目标机误跑打包逻辑；
    # Update-DeployRuntime.ps1 是开发机下载助手（目标机零外网），同样不随包分发。
    Remove-Item -LiteralPath (Join-Path (Join-Path $stagingScripts 'deploy') 'New-ReportCenterDeployPackage.ps1') -Force
    Remove-Item -LiteralPath (Join-Path (Join-Path $stagingScripts 'deploy') 'Update-DeployRuntime.ps1') -Force

    # 安装器源码与构建中间产物不随包（exe 单独落包根），移除整目录避免 bin/obj 膨胀部署包。
    Remove-Item -LiteralPath (Join-Path (Join-Path $stagingScripts 'deploy') 'installer') -Recurse -Force

    # 阶段四：runtime 离线安装包、包根一键脚本、运行时安装入口 bat、安装器 exe 与 README。
    Invoke-RuntimeStaging
    $startScript = Join-Path $repoRoot 'scripts\deploy\Start-ReportCenterDeploy.ps1'
    if (-not (Test-Path -LiteralPath $startScript -PathType Leaf)) {
        throw "一键启动脚本缺失：$startScript"
    }
    Copy-Item -LiteralPath $startScript -Destination (Join-Path $stagingRootFull 'start-deploy.ps1') -Force
    Write-InstallRuntimeBat -TargetPath (Join-Path $stagingRootFull 'install-runtime.bat')
    Invoke-InstallerBuild
    Write-DeployReadme -TargetPath (Join-Path $stagingRootFull 'README-DEPLOY.md')

    # 阶段五：统一转 UTF-8 with BOM，保证目标机 Windows PowerShell 5.1 与 pwsh 均能正确解析中文内容。
    Convert-StagingScriptsToBomUtf8 -StagingDirectory $stagingRootFull
}

# 压缩 staging 为最终 zip：输出到 deploy\ 目录，文件名带时间戳避免覆盖历史包。
function New-DeployZipArchive {
    $archiveName = "hd-report-center-deploy-$(Get-Date -Format 'yyyyMMdd-HHmmss').zip"
    $archivePath = Join-Path $packageOutputFull $archiveName
    New-Item -ItemType Directory -Path $packageOutputFull -Force | Out-Null

    Write-Host "==> 压缩部署包：$archivePath（产物较大，需要数分钟）" -ForegroundColor Cyan
    if (Test-Path -LiteralPath $archivePath) {
        Remove-Item -LiteralPath $archivePath -Force
    }
    Compress-Archive -Path (Join-Path $stagingRootFull '*') -DestinationPath $archivePath -CompressionLevel Optimal

    # 压缩产物校验：zip 不存在或为空说明 Compress-Archive 中断，直接失败而不是交付坏包。
    $archiveItem = Get-Item -LiteralPath $archivePath -ErrorAction SilentlyContinue
    if ($null -eq $archiveItem -or $archiveItem.Length -le 0) {
        throw "部署包压缩失败或产物为空：$archivePath"
    }

    return $archivePath
}

# 输出打包结果摘要：zip 位置与体积、runtime 体积与包总体积、staging 目录与目标机离线首装三步指引。
function Write-PackageSummary {
    param(
        [Parameter(Mandatory)][string]$ArchivePath,
        [Parameter(Mandatory)][double]$ArchiveSizeMb,
        [Parameter(Mandatory)][double]$RuntimeSizeMb,
        [Parameter(Mandatory)][double]$StagingSizeMb
    )

    Write-Host ''
    Write-Host '================ 部署包生成摘要 ================' -ForegroundColor Green
    Write-Host ("zip     {0}  ({1} MB)" -f $ArchivePath, $ArchiveSizeMb)
    Write-Host ("staging {0}（合计 {1} MB，其中 runtime {2} MB；可直接整目录拷贝，不压缩传输）" -f $stagingRootFull, $StagingSizeMb, $RuntimeSizeMb)
    if (-not $SkipRuntime) {
        Write-Host '目标机使用：1) 解压  2) 双击 install-runtime.bat 装运行时（可能需重启一次）  3) 双击 hd-report-center-setup.exe 部署（或按 README 走命令行）'
    }
    else {
        Write-Host '目标机使用：1) 解压  2) 双击 hd-report-center-setup.exe 部署（-SkipRuntime 小包需目标机自备运行环境）'
    }
    Write-Host '详细步骤与常见问题见包内 README-DEPLOY.md。'
}

# 主流程：发布产物 -> 组装 staging -> 压缩 zip -> 输出摘要。
function Invoke-NewDeployPackage {
    # 阶段一：发布前后端；skip 开关用于复用已有产物做增量打包或纯重新组装。
    Invoke-ReleasePublish

    # 阶段二：组装包结构与生成包根脚本、README（nginx 由目标机现网提供，不在包内）。
    Build-DeployStaging

    # 阶段三：统计 staging 体积（runtime 单列），压缩为 zip 并输出交付摘要。
    $runtimeSizeMb = 0.0
    $stagingRuntimePath = Join-Path $stagingRootFull 'runtime'
    if (Test-Path -LiteralPath $stagingRuntimePath -PathType Container) {
        $runtimeSizeMb = [Math]::Round(((Get-ChildItem -LiteralPath $stagingRuntimePath -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 2)
    }
    $stagingSizeMb = [Math]::Round(((Get-ChildItem -LiteralPath $stagingRootFull -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 2)
    $archivePath = New-DeployZipArchive
    $archiveSizeMb = [Math]::Round((Get-Item -LiteralPath $archivePath).Length / 1MB, 2)
    Write-PackageSummary -ArchivePath $archivePath -ArchiveSizeMb $archiveSizeMb -RuntimeSizeMb $runtimeSizeMb -StagingSizeMb $stagingSizeMb
}

Invoke-NewDeployPackage
