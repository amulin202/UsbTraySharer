<#
.SYNOPSIS
    安装 UsbTraySharer 的依赖组件（离线优先；轻装版缺失本地包时自动按 SHA-256 + 数字签名在线拉取并校验）。

.DESCRIPTION
    组件：
      Server  共享端 usbipd-win —— 把本机 USB 设备共享出去（需要 4.0+）。
      Client  使用端 usbip-win2 —— 把其他电脑共享的设备接到本机（含虚拟 USB 控制器驱动，装完需重启）。

    流程：自动提权 → 检查已装版本 → 优先在 packages\ 查找当前架构离线包
          （轻装版无离线包时按 SHA256SUMS.txt 精确版本从官方 GitHub Release 下载到临时目录）
          → 校验 SHA-256 哈希 + 校验 Authenticode 数字签名 → 静默安装到默认目录 → 验证。
    UsbTraySharer 只从默认目录调用这两个工具，请勿更改安装位置。

.PARAMETER Component
    Server（默认）、Client 或 All。

.PARAMETER PackageDir
    安装包目录，默认为本脚本旁边的 packages\。

.PARAMETER Upgrade
    已安装但版本低于安装包时升级。

.PARAMETER AllowedRemoteAddress
    把 usbipd 防火墙入站规则（TCP 3240）限制为这些地址，如 192.168.1.20 或 192.168.1.0/24。
#>
[CmdletBinding()]
param(
    [ValidateSet('Server', 'Client', 'All')]
    [string]$Component = 'Server',
    [string]$PackageDir,
    [switch]$Upgrade,
    [string[]]$AllowedRemoteAddress,
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# 经 -File 重新启动时数组会以 "a,b" 单个字符串传入，这里统一拆开
$AllowedRemoteAddress = @($AllowedRemoteAddress | ForEach-Object { $_ -split ',' } |
    ForEach-Object { $_.Trim() } | Where-Object { $_ })
if (-not $PackageDir) { $PackageDir = Join-Path $PSScriptRoot 'packages' }

$ServerMinimumVersion = [version]'4.0.0'   # UsbTraySharer 依赖 `usbipd state`
$UsbipdExe = Join-Path $env:ProgramFiles 'usbipd-win\usbipd.exe'
$UsbipExe = Join-Path $env:ProgramFiles 'USBip\usbip.exe'
$script:RestartRequired = $false

function Write-Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }
function Write-Ok([string]$Text)   { Write-Host "    $Text" -ForegroundColor Green }
function Write-Warn([string]$Text) { Write-Host "    $Text" -ForegroundColor Yellow }

function Exit-Script([int]$Code) {
    if (-not $NoPause -and $Host.Name -eq 'ConsoleHost') {
        Write-Host ''
        Read-Host '按回车键退出' | Out-Null
    }
    exit $Code
}

function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal $id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function ConvertTo-Version([string]$Text) {
    # "5.3.0" / "0.9.8.1 (x64)" → [version]
    $clean = ($Text -replace '^[^\d]*', '') -replace '[^\d\.].*$', ''
    try { return [version]$clean } catch { return $null }
}

function Get-InstalledVersion([string]$DisplayNameRegex) {
    $keys = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
            'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    $entry = Get-ItemProperty $keys -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -match $DisplayNameRegex } |
        Select-Object -First 1
    if ($entry -and $entry.DisplayVersion) { return ConvertTo-Version $entry.DisplayVersion }
    return $null
}

function Get-MachineArch {
    # PROCESSOR_ARCHITEW6432 在 32 位 PowerShell 中给出真实架构
    $arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
    switch ($arch) {
        'ARM64' { 'arm64' }
        'AMD64' { 'x64' }
        default { throw "不支持的处理器架构：$arch（仅支持 x64 / ARM64）" }
    }
}

function Get-Sha256([string]$Path) {
    # 不依赖 Get-FileHash：从 PowerShell 7 终端启动 5.1 时，继承的 PSModulePath 会让该模块加载失败
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($Path)
    try { ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant() }
    finally { $stream.Dispose(); $sha.Dispose() }
}

function Get-ExpectedHashes {
    $sums = Join-Path $PackageDir 'SHA256SUMS.txt'
    if (-not (Test-Path $sums)) { throw "缺少校验清单：$sums" }
    $map = @{}
    foreach ($line in [IO.File]::ReadAllLines($sums)) {
        if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') { $map[$Matches[2].Trim()] = $Matches[1].ToLowerInvariant() }
    }
    return $map
}

function Get-OfficialDownloadUrl([string]$FileName, [string]$Version) {
    if ($FileName -like 'usbipd-win_*') {
        return "https://github.com/dorssel/usbipd-win/releases/download/v$Version/$FileName"
    }
    if ($FileName -like 'USBip-*') {
        return "https://github.com/vadimgrn/usbip-win2/releases/download/v.$Version/$FileName"
    }
    throw "未知组件安装包，无法推断官方下载地址：$FileName"
}

<#
  优先在 packages\ 中选出匹配 $Regex 的离线安装包；
  若为轻装版（本地无安装包），则按 SHA256SUMS.txt 中记录的精确文件名与哈希在线拉取至临时目录，
  并同样强制通过 SHA-256 哈希 + Authenticode 数字签名双重校验。
#>
function Select-Package([string]$Regex, [string]$Description) {
    $hashes = Get-ExpectedHashes
    $localCandidates = @()
    if (Test-Path $PackageDir) {
        $localCandidates = @(Get-ChildItem $PackageDir -File | ForEach-Object {
            if ($_.Name -match $Regex) {
                [pscustomobject]@{ Name = $_.Name; Path = $_.FullName; Version = ConvertTo-Version $Matches[1]; VersionText = $Matches[1]; IsLocal = $true }
            }
        } | Sort-Object Version -Descending)
    }

    $pick = $null
    if ($localCandidates.Count -gt 0) {
        $pick = $localCandidates[0]
    }
    else {
        # 轻装版：从 SHA256SUMS.txt 查找受信任的精确版本并在线下载
        $manifestCandidates = @($hashes.Keys | ForEach-Object {
            if ($_ -match $Regex) {
                [pscustomobject]@{ Name = $_; Path = (Join-Path $env:TEMP $_); Version = ConvertTo-Version $Matches[1]; VersionText = $Matches[1]; IsLocal = $false }
            }
        } | Sort-Object Version -Descending)
        if ($manifestCandidates.Count -eq 0) {
            throw "安装包目录与校验清单中均没有适用于本机的 $Description 安装包：$PackageDir"
        }
        $pick = $manifestCandidates[0]
        $url = Get-OfficialDownloadUrl $pick.Name $pick.VersionText
        Write-Step "轻装版在线获取 $($pick.Name)"
        Write-Ok "来源：$url"
        $wc = New-Object Net.WebClient
        $wc.Headers.Add('User-Agent', 'UsbTraySharer-Installer')
        try {
            $wc.DownloadFile($url, $pick.Path)
        }
        finally {
            $wc.Dispose()
        }
    }

    Write-Step "校验 $($pick.Name)"
    $expected = $hashes[$pick.Name]
    if (-not $expected) { throw "$($pick.Name) 不在 SHA256SUMS.txt 中，拒绝安装。" }
    $actual = Get-Sha256 $pick.Path
    if ($actual -ne $expected) {
        if (-not $pick.IsLocal -and (Test-Path $pick.Path)) { Remove-Item $pick.Path -Force -ErrorAction SilentlyContinue }
        throw "$($pick.Name) 哈希不匹配（文件可能损坏或被替换），拒绝安装。"
    }
    Write-Ok "SHA-256 校验通过"

    if (-not (Get-Command Get-AuthenticodeSignature -ErrorAction SilentlyContinue)) {
        Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security') -ErrorAction Stop
    }
    $sig = Get-AuthenticodeSignature -FilePath $pick.Path
    if ($sig.Status -ne 'Valid') {
        if (-not $pick.IsLocal -and (Test-Path $pick.Path)) { Remove-Item $pick.Path -Force -ErrorAction SilentlyContinue }
        throw "$($pick.Name) 数字签名无效（$($sig.Status)），拒绝安装。"
    }
    Write-Ok "签名有效：$($sig.SignerCertificate.GetNameInfo('SimpleName', $false))"

    return @{ Path = $pick.Path; Version = $pick.Version; Cleanup = (-not $pick.IsLocal) }
}

# ================================================================ 共享端 usbipd-win

function Install-Server {
    Write-Step '【共享端】usbipd-win'
    $installed = Get-InstalledVersion '^usbipd-win\b'
    if ($installed) { Write-Ok "已安装版本：$installed" } else { Write-Ok '未安装' }

    if (-not $installed -or $installed -lt $ServerMinimumVersion -or $Upgrade) {
        $arch = Get-MachineArch
        $package = Select-Package "^usbipd-win_([\d\.]+)_$arch\.msi$" "usbipd-win ($arch)"
        try {
            if ($installed -and $installed -ge $package.Version) {
                Write-Ok "安装包版本 $($package.Version) 不高于已安装版本，跳过。"
            }
            else {
                Write-Step "静默安装 usbipd-win $($package.Version)"
                $log = Join-Path $env:TEMP ("usbipd-install-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date))
                $p = Start-Process -FilePath 'msiexec.exe' -ArgumentList "/i `"$($package.Path)`" /qn /norestart /l*v `"$log`"" -Wait -PassThru
                switch ($p.ExitCode) {
                    0       { Write-Ok '安装完成。' }
                    3010    { Write-Warn '安装完成，需要重启。'; $script:RestartRequired = $true }
                    1641    { Write-Warn '安装完成，系统将重启。' }
                    1618    { throw '另一个安装程序正在运行，请稍后重试。' }
                    default { throw "msiexec 失败，退出码 $($p.ExitCode)。日志：$log" }
                }
            }
        }
        finally {
            if ($package.Cleanup -and (Test-Path $package.Path)) {
                Remove-Item $package.Path -Force -ErrorAction SilentlyContinue
            }
        }
    }
    else {
        Write-Ok '已安装，跳过（使用 -Upgrade 可用安装包升级）。'
    }

    Write-Step '验证 usbipd-win'
    if (-not (Test-Path $UsbipdExe)) {
        throw "未在默认目录找到 $UsbipdExe。UsbTraySharer 只从该目录调用 usbipd，请使用默认路径安装。"
    }
    Write-Ok "usbipd 版本：$(& $UsbipdExe --version 2>&1 | Select-Object -First 1)"
    $null = & $UsbipdExe state 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('usbipd state 执行失败，请确认版本不低于 {0}。' -f $ServerMinimumVersion) }
    Write-Ok 'usbipd state 可用。'

    $svc = Get-Service -Name usbipd -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne 'Running') { Start-Service usbipd; Write-Ok 'usbipd 服务已启动。' }
    elseif ($svc) { Write-Ok 'usbipd 服务运行中。' }

    if ($AllowedRemoteAddress) {
        Write-Step '限制防火墙来源地址'
        $rules = @(Get-NetFirewallRule -Direction Inbound -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like '*usbipd*' -or $_.Name -like '*usbipd*' })
        if ($rules.Count -eq 0) { Write-Warn '未找到 usbipd 防火墙规则，请手动检查（入站 TCP 3240）。' }
        foreach ($rule in $rules) {
            Set-NetFirewallRule -Name $rule.Name -RemoteAddress $AllowedRemoteAddress
            Write-Ok "防火墙规则“$($rule.DisplayName)”仅放行：$($AllowedRemoteAddress -join ', ')"
        }
    }
    else {
        Write-Warn '提示：共享后 TCP 3240 没有认证，可用 -AllowedRemoteAddress <使用端IP> 限制防火墙来源。'
    }
}

# ================================================================ 使用端 usbip-win2

function Install-Client {
    Write-Step '【使用端】usbip-win2（远程设备驱动）'
    # 注意不能用 'USBip*'：-like 不区分大小写，会误匹配 usbipd-win
    $installed = Get-InstalledVersion '^USBip(\s|$)'
    if ($installed) { Write-Ok "已安装版本：$installed" } else { Write-Ok '未安装' }

    if ($installed -and -not $Upgrade) {
        Write-Ok '已安装，跳过（使用 -Upgrade 可用安装包升级）。'
    }
    else {
        $arch = Get-MachineArch
        $package = Select-Package "^USBip-([\d\.]+)-$arch\.exe$" "usbip-win2 ($arch)"
        try {
            if ($installed -and $installed -ge $package.Version) {
                Write-Ok "安装包版本 $($package.Version) 不高于已安装版本，跳过。"
            }
            else {
                Write-Step "静默安装 usbip-win2 $($package.Version)（所有 USB 3.0 集线器会短暂重置，键鼠可能断开几秒）"
                $log = Join-Path $env:TEMP ("usbip-win2-install-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date))
                # Inno Setup：只装主程序 + 客户端驱动，不装 GUI/SDK/调试符号
                $setupArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /COMPONENTS=`"main,client`" /TASKS=`"vcredist`" /LOG=`"$log`""
                $p = Start-Process -FilePath $package.Path -ArgumentList $setupArgs -Wait -PassThru
                switch ($p.ExitCode) {
                    0       { Write-Ok '安装完成。' }
                    2       { throw '安装被取消。' }
                    5       { throw '安装被取消。' }
                    8       { throw "安装前需要先重启电脑（有挂起的系统更新或驱动操作），重启后再运行本脚本。日志：$log" }
                    default { throw "安装失败，退出码 $($p.ExitCode)。日志：$log" }
                }
                $script:RestartRequired = $true   # 安装包声明了 AlwaysRestart
            }
        }
        finally {
            if ($package.Cleanup -and (Test-Path $package.Path)) {
                Remove-Item $package.Path -Force -ErrorAction SilentlyContinue
            }
        }
    }

    Write-Step '验证 usbip-win2'
    if (-not (Test-Path $UsbipExe)) {
        throw "未在默认目录找到 $UsbipExe。UsbTraySharer 从该目录调用 usbip，请使用默认路径安装。"
    }
    Write-Ok "已安装：$UsbipExe"
}

# ================================================================ 主流程

if (-not (Test-Admin)) {
    Write-Step '需要管理员权限，正在请求提权…'
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    foreach ($kv in $PSBoundParameters.GetEnumerator()) {
        if ($kv.Value -is [switch]) {
            if ($kv.Value.IsPresent) { $argList += "-$($kv.Key)" }
        } elseif ($kv.Value -is [array]) {
            $argList += "-$($kv.Key)"; $argList += ($kv.Value -join ',')
        } else {
            $argList += "-$($kv.Key)"; $argList += "`"$($kv.Value)`""
        }
    }
    try {
        $p = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList $argList -Verb RunAs -Wait -PassThru
        exit $p.ExitCode
    } catch {
        Write-Host '已取消提权，未做任何更改。' -ForegroundColor Yellow
        Exit-Script 1
    }
}

try {
    Write-Ok "安装包目录：$PackageDir"
    if ($Component -in 'Server', 'All') { Install-Server }
    if ($Component -in 'Client', 'All') { Install-Client }

    Write-Host ''
    Write-Host '完成。' -ForegroundColor Green
    if ($script:RestartRequired) {
        Write-Host ''
        $answer = Read-Host '需要重启电脑后才能使用。现在重启吗？(Y/N)'
        if ($answer -match '^[Yy]') { Restart-Computer -Force }
        else { Write-Warn '请稍后手动重启。' }
    }
    Exit-Script 0
}
catch {
    Write-Host ''
    Write-Host "失败：$($_.Exception.Message)" -ForegroundColor Red
    Exit-Script 1
}
