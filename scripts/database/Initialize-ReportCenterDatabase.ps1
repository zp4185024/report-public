<#
.SYNOPSIS
报表中心统一初始化脚本：支持 SqlServer / Oracle / MySql 三种主库的建库（或建 schema 用户）、CodeFirst 建表与种子初始化、以及初始化结果验证。

.DESCRIPTION
脚本分三个阶段执行：
  阶段一：按方言建库或建 schema 用户（幂等，带已存在保护）。
  阶段二：以临时环境变量启动 Admin.NET 子进程，用 CodeFirst 初始化系统表和种子数据。
  阶段三：轮询验证三张关键表齐备、SysUser 有种子行、子进程已监听 TCP 端口。
无论成败，finally 都会强杀子进程、恢复被覆盖的环境变量并删除临时日志文件。

安全约定：
  主库密码只从环境变量 HD_REPORT_CENTER_DB_PASSWORD 读取；Oracle 管理员密码只从
  HD_REPORT_CENTER_ORACLE_ADMIN_PASSWORD 读取；任何参数传入明文密码都会被直接拒绝。
  日志尾部输出前会替换所有已知密码，防止凭据进入终端记录。

新库说明：Admin.NET CodeFirst 天然包含全部报表中心表结构（Rc* 表与 AiAssistant 表），
因此 Oracle/MySql 新库不需要再执行 Apply-*Schema.ps1 等 T-SQL 结构补丁。
存量 SqlServer 数据迁移到 Oracle/MySql 不在本脚本范围内。

.EXAMPLE
pwsh -File ./scripts/database/Initialize-ReportCenterDatabase.ps1 -DbType MySql -Server 127.0.0.1 -Port 3306 -Database hd_report_center -User root
#>
[CmdletBinding()]
param(
    # 目标主库类型：SqlServer / Oracle / MySql；三库共用同一套子进程初始化与验证流程。
    [Parameter(Mandatory = $true)]
    [ValidateSet('SqlServer', 'Oracle', 'MySql')]
    [string]$DbType,

    # SqlServer/MySql 共用：服务器地址与端口（MySql 常规端口为 3306，请在调用时显式传入）。
    [string]$Server = '188.188.2.5',
    [ValidateRange(1, 65535)]
    [int]$Port = 1433,
    [string]$Database = 'hd_report_center',
    [string]$User = 'hdhis',

    # SqlServer 专用：建库排序规则，与旧脚本 Initialize-ReportCenterSqlServer.ps1 默认值一致。
    [string]$Collation = 'Chinese_PRC_CI_AS',

    # MySql 专用：库名排序规则与字符集；建议 MySQL 8.0 + utf8mb4。
    [string]$MySqlCollation = 'utf8mb4_general_ci',
    [string]$MySqlCharset = 'utf8mb4',

    # Oracle 专用：监听主机、端口、服务名、DBA 管理账号，以及要新建的 schema 用户与默认表空间。
    # 管理员密码走环境变量 HD_REPORT_CENTER_ORACLE_ADMIN_PASSWORD；schema 用户密码走 HD_REPORT_CENTER_DB_PASSWORD。
    [string]$OracleHostName,
    [ValidateRange(1, 65535)]
    [int]$OraclePort = 1521,
    [string]$ServiceName,
    [string]$AdminUser,
    [string]$NewUser = 'HD_REPORT_CENTER',
    [string]$NewUserTablespace = 'USERS',

    # 共通：Admin.NET 入口 dll 路径；MySQL/Oracle 驱动也从其同目录加载，缺失时请先 dotnet build/publish。
    [string]$AppDllPath = (Join-Path $PSScriptRoot '..\..\Admin.NET\Admin.NET.Web.Entry\bin\Release\net8.0\Admin.NET.Web.Entry.dll'),

    # 断点续跑：仅允许“库/用户已存在但零用户表”的恢复场景；有数据时仍然拒绝。
    [switch]$ResumeEmptyDatabase,

    # 已初始化保护性跳过：目标库/用户已存在且已有用户表时不报错直接退出，供部署脚本重复执行。
    [switch]$SkipIfExisting,

    [ValidateRange(30, 1800)]
    [int]$InitializationTimeoutSeconds = 300
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 三张关键表是“宿主系统用户表 + 报表中心模板表 + XLSX 映射表”的最小集合，全部齐备即认为 CodeFirst 完成。
$script:requiredTableNames = @('SysUser', 'RcReportTemplate', 'RcExchangeMapping')

# MySQL/Oracle 分支通过反射加载的 ADO.NET 连接类型缓存；SqlServer 分支始终使用系统自带 SqlClient，不读取该变量。
$script:providerConnectionType = $null

# 校验 Assert Safe Sql Identifier 的条件：把库名、用户名等拼进 DDL 前先限制为安全标识符字符集。
function Assert-SafeSqlIdentifier {
    param(
        [Parameter(Mandatory)]
        [string]$Value,
        [Parameter(Mandatory)]
        [string]$DisplayName,
        [int]$MaxLength
    )

    # 建库/建用户语句不支持把这些名字作为 SQL 参数绑定，必须先做白名单字符校验防注入。
    if ($Value -notmatch '^[A-Za-z0-9_]+$') {
        throw "$DisplayName 只能包含字母、数字和下划线。"
    }

    if ($MaxLength -gt 0 -and $Value.Length -gt $MaxLength) {
        throw "$DisplayName 长度不能超过 $MaxLength 个字符。"
    }
}

# 校验 Assert Safe Network Endpoint 的条件：Oracle 主机名与服务名允许点分域名形式，但禁止注入字符。
function Assert-SafeNetworkEndpoint {
    param(
        [Parameter(Mandatory)]
        [string]$Value,
        [Parameter(Mandatory)]
        [string]$DisplayName
    )

    # EZConnect 数据源形如 host:port/service，这里只校验单个主机名或服务名片段。
    if ($Value -notmatch '^[A-Za-z0-9._-]+$') {
        throw "$DisplayName 只能包含字母、数字、点、下划线和连字符。"
    }
}

# 查询或读取 Get Sanitized Log Tail 数据：返回多个日志文件的尾部内容并把所有已知密码替换为掩码。
function Get-SanitizedLogTail {
    param(
        [Parameter(Mandatory)]
        [string[]]$Paths,
        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [string[]]$Passwords
    )

    # 失败时只返回少量日志，并把运行时与 Oracle 管理员密码都替换掉，防止凭据进入终端记录。
    $sanitized = $Paths |
        Where-Object { Test-Path -LiteralPath $_ } |
        ForEach-Object { Get-Content -LiteralPath $_ -Tail 20 -ErrorAction SilentlyContinue }
    foreach ($password in $Passwords) {
        if ([string]::IsNullOrWhiteSpace($password)) {
            continue
        }

        $escapedPassword = [Regex]::Escape($password)
        $sanitized = $sanitized | ForEach-Object { $_ -replace $escapedPassword, '***' }
    }

    return $sanitized
}

# 执行 Invoke Sql Scalar 核心流程：对 SQL Server 打开连接执行单值查询并返回标量结果。
function Invoke-SqlScalar {
    param(
        [Parameter(Mandatory)]
        [string]$ConnectionString,
        [Parameter(Mandatory)]
        [string]$CommandText,
        [hashtable]$Parameters = @{}
    )

    $connection = [System.Data.SqlClient.SqlConnection]::new($ConnectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $CommandText
        $command.CommandTimeout = 60

        foreach ($entry in $Parameters.GetEnumerator()) {
            $parameter = $command.Parameters.AddWithValue($entry.Key, $entry.Value)
            $parameter | Out-Null
        }

        $result = $command.ExecuteScalar()
        if ($null -eq $result -or $result -is [DBNull]) {
            return $null
        }

        return $result
    }
    finally {
        $connection.Dispose()
    }
}

# 执行 Invoke Sql Non Query 核心流程：对 SQL Server 打开连接执行 DDL/DML 语句并丢弃返回值。
function Invoke-SqlNonQuery {
    param(
        [Parameter(Mandatory)]
        [string]$ConnectionString,
        [Parameter(Mandatory)]
        [string]$CommandText
    )

    $connection = [System.Data.SqlClient.SqlConnection]::new($ConnectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $CommandText
        $command.CommandTimeout = 120
        $command.ExecuteNonQuery() | Out-Null
    }
    finally {
        $connection.Dispose()
    }
}

# 构建 New Report Center Connection String 内容：用结构化构造器拼 SQL Server 连接串，处理密码特殊字符。
function New-ReportCenterConnectionString {
    param(
        [Parameter(Mandatory)]
        [string]$InitialCatalog,
        [Parameter(Mandatory)]
        [string]$Password
    )

    # 使用结构化构造器处理密码中可能存在的分号等特殊字符。
    $builder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new()
    $builder['Data Source'] = "$Server,$Port"
    $builder['Initial Catalog'] = $InitialCatalog
    $builder['User ID'] = $User
    $builder['Password'] = $Password
    $builder['Encrypt'] = $false
    $builder['TrustServerCertificate'] = $true
    $builder['Connect Timeout'] = 15
    $builder['Application Name'] = 'hd-report-center-bootstrap'
    return $builder.ConnectionString
}

# 构建 New MySql Connection String 内容：用通用连接串构造器拼 MySqlConnector 连接串，可附带默认 schema。
function New-MySqlConnectionString {
    param(
        [AllowEmptyString()]
        [string]$InitialSchema,
        [Parameter(Mandatory)]
        [string]$Password
    )

    # 通用 DbConnectionStringBuilder 对含分号密码自动加引号；MySqlConnector 按键名原样解析。
    $builder = [System.Data.Common.DbConnectionStringBuilder]::new()
    $builder['Server'] = $Server
    $builder['Port'] = $Port
    $builder['Uid'] = $User
    $builder['Pwd'] = $Password
    $builder['Charset'] = $MySqlCharset
    $builder['ConnectionTimeout'] = 15
    if (-not [string]::IsNullOrEmpty($InitialSchema)) {
        $builder['Database'] = $InitialSchema
    }

    return $builder.ConnectionString
}

# 构建 New Oracle Connection String 内容：EZConnect 数据源加 schema 用户凭据，密码交给通用构造器转义。
function New-OracleConnectionString {
    param(
        [Parameter(Mandatory)]
        [string]$SchemaUser,
        [Parameter(Mandatory)]
        [string]$SchemaPassword
    )

    # ODP.NET 托管驱动接受 host:port/service 形式的 EZConnect 数据源，无需 tnsnames.ora。
    $builder = [System.Data.Common.DbConnectionStringBuilder]::new()
    $builder['Data Source'] = "$OracleHostName`:$OraclePort/$ServiceName"
    $builder['User Id'] = $SchemaUser
    $builder['Password'] = $SchemaPassword
    $builder['Connection Timeout'] = 15
    return $builder.ConnectionString
}

# 按 Target Database Type 加载后端产物目录内的 ADO.NET 驱动程序集，供 MySQL/Oracle 分支反射构造连接。
function Import-ProviderDriverAssembly {
    param(
        [Parameter(Mandatory)]
        [string]$ResolvedAppDllPath,
        [Parameter(Mandatory)]
        [ValidateSet('MySql', 'Oracle')]
        [string]$TargetDbType
    )

    # 驱动 dll 与入口 dll 同目录（dotnet build/publish 输出），缺失说明后端尚未编译，提前失败并给出指引。
    $driverFileName = if ($TargetDbType -eq 'MySql') { 'MySqlConnector.dll' } else { 'Oracle.ManagedDataAccess.dll' }
    $driverPath = Join-Path (Split-Path -Parent $ResolvedAppDllPath) $driverFileName
    if (-not (Test-Path -LiteralPath $driverPath -PathType Leaf)) {
        throw "未在后端产物目录找到驱动 $driverFileName，请先执行 dotnet build -c Release 生成后端产物后重试：$driverPath"
    }

    # MySQL/Oracle 驱动面向 .NET 6+，Windows PowerShell 5.1 的 .NET Framework 无法加载，必须使用 pwsh 7。
    if ($PSVersionTable.PSVersion.Major -lt 7) {
        throw 'MySQL/Oracle 初始化需要 PowerShell 7（pwsh）运行时加载 .NET 驱动，请改用 pwsh 执行本脚本。'
    }

    # LoadFrom 上下文会自动回退到程序集所在目录解析依赖，MySqlConnector 依赖的 System.Memory 等可一并加载。
    return [System.Reflection.Assembly]::LoadFrom($driverPath)
}

# 执行 Invoke Provider Scalar 核心流程：对反射构造的 MySQL/Oracle 连接执行单值查询，返回标量结果。
function Invoke-ProviderScalar {
    param(
        [Parameter(Mandatory)]
        [string]$ConnectionString,
        [Parameter(Mandatory)]
        [string]$CommandText,
        [hashtable]$Parameters = @{},

        # 绑定参数前缀：MySqlConnector 用 @Name（参数名与 SQL 中一致），ODP.NET 用 :Name（参数名不带冒号）。
        [ValidateSet('@', ':', '')]
        [string]$ParameterPrefix = '@'
    )

    $connection = [Activator]::CreateInstance($script:providerConnectionType, @($ConnectionString))
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $CommandText
        $command.CommandTimeout = 60

        # 统一走 CreateParameter + 参数对象绑定，杜绝把查询值拼进 SQL 文本。
        foreach ($entry in $Parameters.GetEnumerator()) {
            $parameter = $command.CreateParameter()
            $parameter.ParameterName = "$ParameterPrefix$($entry.Key)"
            $parameter.Value = $entry.Value
            $command.Parameters.Add($parameter) | Out-Null
        }

        $result = $command.ExecuteScalar()
        if ($null -eq $result -or $result -is [DBNull]) {
            return $null
        }

        return $result
    }
    finally {
        $connection.Dispose()
    }
}

# 执行 Invoke Provider Non Query 核心流程：对反射构造的 MySQL/Oracle 连接执行 DDL 语句并丢弃返回值。
function Invoke-ProviderNonQuery {
    param(
        [Parameter(Mandatory)]
        [string]$ConnectionString,
        [Parameter(Mandatory)]
        [string]$CommandText
    )

    $connection = [Activator]::CreateInstance($script:providerConnectionType, @($ConnectionString))
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $CommandText
        $command.CommandTimeout = 120
        $command.ExecuteNonQuery() | Out-Null
    }
    finally {
        $connection.Dispose()
    }
}

# 初始化 Sql Server Database：存在性保护、必要时建库并回查排序规则，返回 Created/Resume/Skipped 状态。
function Initialize-SqlServerDatabase {
    param(
        [Parameter(Mandatory)]
        [string]$MasterConnectionString,
        [Parameter(Mandatory)]
        [string]$TargetConnectionString
    )

    # 阶段一：在 master 库做存在性保护，本脚本只用于首次初始化，不会覆盖或改造已存在的库。
    $existingDatabaseId = Invoke-SqlScalar `
        -ConnectionString $MasterConnectionString `
        -CommandText 'SELECT DB_ID(@DatabaseName);' `
        -Parameters @{ '@DatabaseName' = $Database }
    if ($null -ne $existingDatabaseId) {
        # 已存在：按用户表数量区分“已初始化可跳过”和“空库可续跑”两种放行条件，其余拒绝。
        $existingTableCount = [int64](Invoke-SqlScalar `
                -ConnectionString $TargetConnectionString `
                -CommandText 'SELECT COUNT_BIG(1) FROM sys.tables;')
        if ($existingTableCount -gt 0) {
            if ($SkipIfExisting) {
                Write-Host "目标库 $Database 已有 $existingTableCount 张表，按 SkipIfExisting 跳过初始化。"
                return 'Skipped'
            }

            throw "目标数据库 $Database 已存在且有 $existingTableCount 张表，为避免覆盖数据已拒绝继续。"
        }

        if (-not $ResumeEmptyDatabase) {
            throw "目标数据库 $Database 已存在，为避免覆盖数据已拒绝继续（空库续跑请加 -ResumeEmptyDatabase）。"
        }

        Write-Host "目标库已存在且为空库，将续跑 Admin.NET 建表和种子初始化。"
        return 'Resume'
    }

    # 阶段二：创建数据库时显式指定排序规则，并在建库后回查，防止服务器默认排序规则漂移。
    Write-Host "正在创建数据库 $Database（$Collation）..."
    Invoke-SqlNonQuery `
        -ConnectionString $MasterConnectionString `
        -CommandText "CREATE DATABASE [$Database] COLLATE $Collation;"

    $actualCollation = Invoke-SqlScalar `
        -ConnectionString $MasterConnectionString `
        -CommandText 'SELECT collation_name FROM sys.databases WHERE name = @DatabaseName;' `
        -Parameters @{ '@DatabaseName' = $Database }
    if ($actualCollation -ne $Collation) {
        throw "数据库已创建，但排序规则为 $actualCollation，与要求的 $Collation 不一致。"
    }

    return 'Created'
}

# 初始化 My Sql Database：查 information_schema 保护已存在库，必要时按指定字符集与排序规则建库。
function Initialize-MySqlDatabase {
    param(
        [Parameter(Mandatory)]
        [string]$AdminConnectionString,
        [Parameter(Mandatory)]
        [string]$TargetConnectionString
    )

    # 阶段一：通过 information_schema 判断目标 schema 是否已存在，避免 CREATE DATABASE 直接撞错。
    $existingSchemaCount = [int64](Invoke-ProviderScalar `
            -ConnectionString $AdminConnectionString `
            -CommandText 'SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @SchemaName;' `
            -Parameters @{ '@SchemaName' = $Database } `
            -ParameterPrefix '@')
    if ($existingSchemaCount -gt 0) {
        # 已存在：按该 schema 的用户表数量区分“已初始化可跳过”和“空库可续跑”，其余拒绝继续。
        $existingTableCount = [int64](Invoke-ProviderScalar `
                -ConnectionString $TargetConnectionString `
                -CommandText 'SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @SchemaName;' `
                -Parameters @{ '@SchemaName' = $Database } `
                -ParameterPrefix '@')
        if ($existingTableCount -gt 0) {
            if ($SkipIfExisting) {
                Write-Host "目标库 $Database 已有 $existingTableCount 张表，按 SkipIfExisting 跳过初始化。"
                return 'Skipped'
            }

            throw "目标数据库 $Database 已存在且有 $existingTableCount 张表，为避免覆盖数据已拒绝继续。"
        }

        if (-not $ResumeEmptyDatabase) {
            throw "目标数据库 $Database 已存在，为避免覆盖数据已拒绝继续（空库续跑请加 -ResumeEmptyDatabase）。"
        }

        Write-Host "目标库已存在且为空库，将续跑 Admin.NET 建表和种子初始化。"
        return 'Resume'
    }

    # 阶段二：建库并固定字符集与排序规则；库名已通过安全标识符校验，此处用反引号包裹防保留字冲突。
    Write-Host "正在创建 MySQL 数据库 $Database（$MySqlCharset / $MySqlCollation）..."
    $createStatement = 'CREATE DATABASE `' + $Database + '` CHARACTER SET ' + $MySqlCharset + ' COLLATE ' + $MySqlCollation + ';'
    Invoke-ProviderNonQuery -ConnectionString $AdminConnectionString -CommandText $createStatement
    return 'Created'
}

# 判断 Test Oracle User Exists 条件：优先查 Oracle 23ai 的 db_users 视图，旧版本回退 all_users。
function Test-OracleUserExists {
    param(
        [Parameter(Mandatory)]
        [string]$AdminConnectionString,
        [Parameter(Mandatory)]
        [string]$TargetUser
    )

    # Oracle 23ai 用 db_users 取代 dba_users；ORA-00942 说明实例是旧版本，回退 all_users 重查。
    try {
        $userCount = [int64](Invoke-ProviderScalar `
                -ConnectionString $AdminConnectionString `
                -CommandText 'SELECT COUNT(*) FROM db_users WHERE username = :UserName' `
                -Parameters @{ 'UserName' = $TargetUser } `
                -ParameterPrefix ':')
        return $userCount -gt 0
    }
    catch {
        $isMissingView = $_.Exception.Message -match 'ORA-00942'
        if (-not $isMissingView) {
            throw
        }
    }

    $legacyUserCount = [int64](Invoke-ProviderScalar `
            -ConnectionString $AdminConnectionString `
            -CommandText 'SELECT COUNT(*) FROM all_users WHERE username = :UserName' `
            -Parameters @{ 'UserName' = $TargetUser } `
            -ParameterPrefix ':')
    return $legacyUserCount -gt 0
}

# 初始化 Oracle User Schema：以管理员连接建 schema 用户、授权并设置表空间配额，带已存在保护。
function Initialize-OracleUserSchema {
    param(
        [Parameter(Mandatory)]
        [string]$AdminConnectionString,
        [Parameter(Mandatory)]
        [string]$TargetConnectionString,
        [Parameter(Mandatory)]
        [string]$TargetUser,
        [Parameter(Mandatory)]
        [string]$TargetUserPassword
    )

    # 阶段一：以管理员身份查 db_users/all_users 判断 schema 用户是否已存在。
    $userExists = Test-OracleUserExists -AdminConnectionString $AdminConnectionString -TargetUser $TargetUser
    if ($userExists) {
        # 已存在：以新用户连接统计 user_tables，区分“已初始化可跳过”和“空 schema 可续跑”。
        $existingTableCount = [int64](Invoke-ProviderScalar `
                -ConnectionString $TargetConnectionString `
                -CommandText 'SELECT COUNT(*) FROM user_tables')
        if ($existingTableCount -gt 0) {
            if ($SkipIfExisting) {
                Write-Host "Oracle 用户 $TargetUser 已存在且拥有 $existingTableCount 张表，按 SkipIfExisting 跳过初始化。"
                return 'Skipped'
            }

            throw "Oracle 用户 $TargetUser 已存在且有 $existingTableCount 张表，为避免覆盖数据已拒绝继续。"
        }

        if (-not $ResumeEmptyDatabase) {
            throw "Oracle 用户 $TargetUser 已存在，为避免覆盖数据已拒绝继续（空 schema 续跑请加 -ResumeEmptyDatabase）。"
        }

        Write-Host "Oracle 用户已存在且 schema 为空，将续跑 Admin.NET 建表和种子初始化。"
        return 'Resume'
    }

    # 阶段二：创建 schema 用户。密码可能含特殊字符，用双引号包裹并把内部双引号转义为两个双引号。
    Write-Host "正在创建 Oracle 用户 $TargetUser（默认表空间 $NewUserTablespace）..."
    $escapedPassword = $TargetUserPassword.Replace('"', '""')
    $createUserStatement = 'CREATE USER "' + $TargetUser + '" IDENTIFIED BY "' + $escapedPassword + '"' +
        ' DEFAULT TABLESPACE "' + $NewUserTablespace + '" QUOTA UNLIMITED ON "' + $NewUserTablespace + '"'
    Invoke-ProviderNonQuery -ConnectionString $AdminConnectionString -CommandText $createUserStatement

    # 阶段三：最小授权。CodeFirst 只需要建表与连接；序列/视图由应用层雪花 ID 与配置开关规避。
    $grantStatement = 'GRANT CREATE SESSION, CREATE TABLE TO "' + $TargetUser + '"'
    Invoke-ProviderNonQuery -ConnectionString $AdminConnectionString -CommandText $grantStatement
    return 'Created'
}

# 查询 Get User Table Count 数据：按方言统计目标库/用户下的全部用户表数量，用于完成度汇报。
function Get-UserTableCount {
    param(
        [Parameter(Mandatory)]
        [string]$DbType,
        [Parameter(Mandatory)]
        [string]$TargetConnectionString
    )

    if ($DbType -eq 'SqlServer') {
        return [int64](Invoke-SqlScalar `
                -ConnectionString $TargetConnectionString `
                -CommandText 'SELECT COUNT_BIG(1) FROM sys.tables;')
    }

    if ($DbType -eq 'MySql') {
        return [int64](Invoke-ProviderScalar `
                -ConnectionString $TargetConnectionString `
                -CommandText 'SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @SchemaName;' `
                -Parameters @{ '@SchemaName' = $Database } `
                -ParameterPrefix '@')
    }

    # Oracle 分支：以 schema 用户自身连接查 user_tables。
    return [int64](Invoke-ProviderScalar `
            -ConnectionString $TargetConnectionString `
            -CommandText 'SELECT COUNT(*) FROM user_tables')
}

# 查询 Get Required Table Count 数据：按方言统计三张关键表已建成的数量，作为轮询初始化的首要条件。
function Get-RequiredTableCount {
    param(
        [Parameter(Mandatory)]
        [string]$DbType,
        [Parameter(Mandatory)]
        [string]$TargetConnectionString
    )

    if ($DbType -eq 'SqlServer') {
        $nameFilter = ($script:requiredTableNames | ForEach-Object { "N'$_'" }) -join ', '
        return [int64](Invoke-SqlScalar `
                -ConnectionString $TargetConnectionString `
                -CommandText "SELECT COUNT_BIG(1) FROM sys.tables WHERE name IN ($nameFilter);")
    }

    if ($DbType -eq 'MySql') {
        $nameFilter = ($script:requiredTableNames | ForEach-Object { "'$_'" }) -join ', '
        return [int64](Invoke-ProviderScalar `
                -ConnectionString $TargetConnectionString `
                -CommandText 'SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @SchemaName AND table_name IN (' + $nameFilter + ');' `
                -Parameters @{ '@SchemaName' = $Database } `
                -ParameterPrefix '@')
    }

    # Oracle 分支：默认大写存储，按大写表名匹配。
    $oracleNameFilter = ($script:requiredTableNames | ForEach-Object { "'" + $_.ToUpperInvariant() + "'" }) -join ', '
    return [int64](Invoke-ProviderScalar `
            -ConnectionString $TargetConnectionString `
            -CommandText 'SELECT COUNT(*) FROM user_tables WHERE table_name IN (' + $oracleNameFilter + ')')
}

# 查询 Get Sys User Seed Row Count 数据：按方言统计 SysUser 种子行数，确认种子初始化真正执行完成。
function Get-SysUserSeedRowCount {
    param(
        [Parameter(Mandatory)]
        [string]$DbType,
        [Parameter(Mandatory)]
        [string]$TargetConnectionString
    )

    if ($DbType -eq 'SqlServer') {
        return [int64](Invoke-SqlScalar `
                -ConnectionString $TargetConnectionString `
                -CommandText 'SELECT COUNT_BIG(1) FROM dbo.SysUser;')
    }

    if ($DbType -eq 'MySql') {
        # 库名已通过安全标识符校验，反引号包裹用于防御保留字；表名保持 CodeFirst 创建时的混合大小写。
        $countStatement = 'SELECT COUNT(*) FROM `' + $Database + '`.SysUser;'
        return [int64](Invoke-ProviderScalar `
                -ConnectionString $TargetConnectionString `
                -CommandText $countStatement `
                -ParameterPrefix '@')
    }

    # Oracle 分支：不加引号的标识符按大写解析，与 CodeFirst 未引号建表行为一致。
    return [int64](Invoke-ProviderScalar `
            -ConnectionString $TargetConnectionString `
            -CommandText 'SELECT COUNT(*) FROM SysUser')
}

# 执行 Invoke Report Center Initialization 核心流程：启动 Admin.NET 子进程做 CodeFirst 建表与种子，并轮询验证完成。
function Invoke-ReportCenterInitialization {
    param(
        [Parameter(Mandatory)]
        [string]$DbType,
        [Parameter(Mandatory)]
        [string]$TargetConnectionString,
        [Parameter(Mandatory)]
        [string]$ResolvedAppDllPath,
        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [string[]]$SanitizePasswords,
        [Parameter(Mandatory)]
        [int]$TimeoutSeconds
    )

    # 阶段一：备份将被覆盖的环境变量，仅临时子进程开启建表和种子；正常运行配置始终保持关闭。
    $environmentKeys = @(
        'HD_REPORT_CENTER_DB_CONNECTION_STRING',
        'HD_REPORT_CENTER_DB_INITIALIZE'
    )
    $previousEnvironment = @{}
    foreach ($key in $environmentKeys) {
        $previousEnvironment[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
    }

    $stdoutPath = [System.IO.Path]::GetTempFileName()
    $stderrPath = [System.IO.Path]::GetTempFileName()
    $initializationProcess = $null
    $tableCount = 0

    try {
        # 阶段二：写入目标连接串与一次性初始化开关，再以随机端口启动子进程；项目会过滤托管日志，不依赖文本判断。
        $env:HD_REPORT_CENTER_DB_CONNECTION_STRING = $TargetConnectionString
        $env:HD_REPORT_CENTER_DB_INITIALIZE = 'true'

        $workingDirectory = Split-Path -Parent $ResolvedAppDllPath
        $arguments = "`"$ResolvedAppDllPath`" --urls http://127.0.0.1:0"
        $initializationProcess = Start-Process `
            -FilePath 'dotnet' `
            -ArgumentList $arguments `
            -WorkingDirectory $workingDirectory `
            -WindowStyle Hidden `
            -RedirectStandardOutput $stdoutPath `
            -RedirectStandardError $stderrPath `
            -PassThru

        Write-Host '正在使用 Admin.NET CodeFirst 初始化系统表和种子数据...'
        $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
        $isReady = $false
        while ([DateTime]::UtcNow -lt $deadline) {
            # 子进程提前退出说明启动失败，输出脱敏日志尾部帮助定位，并保留数据库供排查。
            $initializationProcess.Refresh()
            if ($initializationProcess.HasExited) {
                $tail = Get-SanitizedLogTail -Paths @($stdoutPath, $stderrPath) -Passwords $SanitizePasswords
                throw "Admin.NET 初始化进程提前退出（退出码 $($initializationProcess.ExitCode)）。`n$($tail -join [Environment]::NewLine)"
            }

            # 完成条件：三张关键表齐备 + SysUser 有种子行 + 子进程已监听 TCP 端口。
            $requiredTableCount = Get-RequiredTableCount -DbType $DbType -TargetConnectionString $TargetConnectionString

            $sysUserCount = 0
            if ([int64]$requiredTableCount -eq $script:requiredTableNames.Count) {
                $sysUserCount = Get-SysUserSeedRowCount -DbType $DbType -TargetConnectionString $TargetConnectionString
            }

            $applicationStarted = [bool](Get-NetTCPConnection `
                    -State Listen `
                    -OwningProcess $initializationProcess.Id `
                    -ErrorAction SilentlyContinue)
            if ([int64]$requiredTableCount -eq $script:requiredTableNames.Count -and
                [int64]$sysUserCount -gt 0 -and $applicationStarted) {
                $isReady = $true
                break
            }

            Start-Sleep -Seconds 1
        }

        if (-not $isReady) {
            throw "Admin.NET 在 $TimeoutSeconds 秒内未完成初始化。数据库保留供排查，未执行任何模板迁移。"
        }

        # 阶段三：汇总建表数量并输出完成消息。
        $tableCount = Get-UserTableCount -DbType $DbType -TargetConnectionString $TargetConnectionString
        Write-Host "数据库初始化完成：用户表已有种子数据，共创建 $tableCount 张表。"
    }
    finally {
        # 无论成败：强杀子进程、恢复全部被覆盖的环境变量、删除临时日志文件。
        if ($null -ne $initializationProcess) {
            $initializationProcess.Refresh()
            if (-not $initializationProcess.HasExited) {
                Stop-Process -Id $initializationProcess.Id -Force -ErrorAction SilentlyContinue
                $initializationProcess.WaitForExit(5000) | Out-Null
            }
            $initializationProcess.Dispose()
        }

        foreach ($key in $environmentKeys) {
            [Environment]::SetEnvironmentVariable($key, $previousEnvironment[$key], 'Process')
        }

        Remove-Item -LiteralPath $stdoutPath, $stderrPath -Force -ErrorAction SilentlyContinue
    }
}

# ===== 主流程 =====

# 阶段一：按方言校验参数与标识符，任何非法输入都在触碰数据库前失败。
if ($DbType -eq 'SqlServer') {
    Assert-SafeSqlIdentifier -Value $Database -DisplayName '数据库名'
    Assert-SafeSqlIdentifier -Value $Collation -DisplayName '排序规则'
}
elseif ($DbType -eq 'MySql') {
    Assert-SafeSqlIdentifier -Value $Database -DisplayName '数据库名'
    Assert-SafeSqlIdentifier -Value $MySqlCollation -DisplayName 'MySQL 排序规则'
    Assert-SafeSqlIdentifier -Value $MySqlCharset -DisplayName 'MySQL 字符集'
}
else {
    Assert-SafeNetworkEndpoint -Value $OracleHostName -DisplayName 'Oracle 主机名'
    Assert-SafeNetworkEndpoint -Value $ServiceName -DisplayName 'Oracle 服务名'
    Assert-SafeSqlIdentifier -Value $AdminUser -DisplayName 'Oracle 管理员用户名' -MaxLength 30
    Assert-SafeSqlIdentifier -Value $NewUser -DisplayName 'Oracle 新用户名' -MaxLength 30
    Assert-SafeSqlIdentifier -Value $NewUserTablespace -DisplayName 'Oracle 表空间名' -MaxLength 30
}

# 阶段二：读取密码环境变量。拒绝参数明文密码，凭据只允许来自环境变量。
$password = $env:HD_REPORT_CENTER_DB_PASSWORD
if ([string]::IsNullOrWhiteSpace($password)) {
    throw '未设置 HD_REPORT_CENTER_DB_PASSWORD，拒绝在命令参数或脚本中接收明文密码。'
}

$sanitizePasswords = @($password)
$oracleAdminPassword = $null
if ($DbType -eq 'Oracle') {
    $oracleAdminPassword = $env:HD_REPORT_CENTER_ORACLE_ADMIN_PASSWORD
    if ([string]::IsNullOrWhiteSpace($oracleAdminPassword)) {
        throw '未设置 HD_REPORT_CENTER_ORACLE_ADMIN_PASSWORD，Oracle 建用户需要 DBA 管理员凭据，拒绝在命令参数中接收明文密码。'
    }

    $sanitizePasswords = @($password, $oracleAdminPassword)
}

# 阶段三：解析入口 dll 并为 MySQL/Oracle 加载驱动；入口 dll 是子进程启动与驱动加载的共同前提。
$resolvedAppDllPath = (Resolve-Path -LiteralPath $AppDllPath).Path
if ($DbType -eq 'MySql') {
    $driverAssembly = Import-ProviderDriverAssembly -ResolvedAppDllPath $resolvedAppDllPath -TargetDbType 'MySql'
    $script:providerConnectionType = $driverAssembly.GetType('MySqlConnector.MySqlConnection', $true)
}
elseif ($DbType -eq 'Oracle') {
    $driverAssembly = Import-ProviderDriverAssembly -ResolvedAppDllPath $resolvedAppDllPath -TargetDbType 'Oracle'
    $script:providerConnectionType = $driverAssembly.GetType('Oracle.ManagedDataAccess.Client.OracleConnection', $true)
}

# 阶段四：构造管理员/目标连接串并执行建库（或建 schema 用户）；返回 Skipped 时整体视为成功退出。
switch ($DbType) {
    'SqlServer' {
        $masterConnectionString = New-ReportCenterConnectionString -InitialCatalog 'master' -Password $password
        $targetConnectionString = New-ReportCenterConnectionString -InitialCatalog $Database -Password $password
        $initializationState = Initialize-SqlServerDatabase `
            -MasterConnectionString $masterConnectionString `
            -TargetConnectionString $targetConnectionString
    }
    'MySql' {
        $adminConnectionString = New-MySqlConnectionString -InitialSchema '' -Password $password
        $targetConnectionString = New-MySqlConnectionString -InitialSchema $Database -Password $password
        $initializationState = Initialize-MySqlDatabase `
            -AdminConnectionString $adminConnectionString `
            -TargetConnectionString $targetConnectionString
    }
    'Oracle' {
        # Oracle 用户名统一大写存储：校验时按原值，创建与连接时按大写，避免引号保留小写带来的连接歧义。
        $oracleTargetUser = $NewUser.ToUpperInvariant()
        $adminConnectionString = New-OracleConnectionString -SchemaUser $AdminUser.ToUpperInvariant() -SchemaPassword $oracleAdminPassword
        $targetConnectionString = New-OracleConnectionString -SchemaUser $oracleTargetUser -SchemaPassword $password
        $initializationState = Initialize-OracleUserSchema `
            -AdminConnectionString $adminConnectionString `
            -TargetConnectionString $targetConnectionString `
            -TargetUser $oracleTargetUser `
            -TargetUserPassword $password
    }
}

if ($initializationState -eq 'Skipped') {
    Write-Host '目标库已初始化，跳过本次初始化流程。'
    exit 0
}

# 阶段五：子进程 CodeFirst 建表 + 种子 + 轮询验证；finally 保证进程、环境变量与临时文件被清理。
Invoke-ReportCenterInitialization `
    -DbType $DbType `
    -TargetConnectionString $targetConnectionString `
    -ResolvedAppDllPath $resolvedAppDllPath `
    -SanitizePasswords $sanitizePasswords `
    -TimeoutSeconds $InitializationTimeoutSeconds
