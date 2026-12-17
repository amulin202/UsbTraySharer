<#
.SYNOPSIS
    构建、校验并打包单架构 Release（不再混装多架构依赖），输出 Offline 完整离线包与可选 Lite 轻装包及 SHA-256 校验文件。
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\Build-Release.ps1
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\Build-Release.ps1 -PackageMode Both
#>
[CmdletBinding()]
param(
    [string]$Tag,
    [ValidateSet('x64', 'arm64')]
    [string]$Architecture = 'x64',
    [ValidateSet('Offline', 'Lite', 'Both')]
    [string]$PackageMode = 'Both',
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$scriptRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$projectRoot = Split-Path -Parent $scriptRoot
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $projectRoot 'artifacts' }
$projectPath = Join-Path $projectRoot 'UsbTraySharer.csproj'
[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$version = $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "版本号格式错误：$version" }
if ($Tag -and $Tag -cne "v$version") { throw "标签 $Tag 与项目版本 v$version 不一致。" }
[xml]$manifest = Get-Content -LiteralPath (Join-Path $projectRoot 'Resources\app.manifest') -Raw
$manifestVersion = $manifest.SelectSingleNode('/*[local-name()="assembly"]/*[local-name()="assemblyIdentity"]/@version').Value
if ($manifestVersion -ne $version) { throw '应用清单版本与项目版本不一致。' }

$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$platformTarget = if ($Architecture -eq 'arm64') { 'ARM64' } else { 'x64' }
$expectedMachine = if ($Architecture -eq 'arm64') { 0xAA64 } else { 0x8664 }

function Build-OnePackage([string]$Mode) {
    $suffix = if ($Mode -eq 'Lite') { "-lite" } else { "" }
    $buildDirectory = Join-Path $OutputDirectory ("build\win-$Architecture-$Mode-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $buildDirectory -Force | Out-Null

    try {
    & dotnet build $projectPath -c Release --nologo --output $buildDirectory `
        "-p:PlatformTarget=$platformTarget" "-p:PackageArch=$Architecture" "-p:PackageMode=$Mode" `
        '-p:ContinuousIntegrationBuild=true' '-p:DebugType=None' '-p:DebugSymbols=false'
    if ($LASTEXITCODE -ne 0) { throw "Release ($Mode) 构建失败，退出码：$LASTEXITCODE" }

    $executable = Join-Path $buildDirectory 'UsbTraySharer.exe'
    $assembly = [Reflection.AssemblyName]::GetAssemblyName($executable)
    $fileInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable)
    if ($assembly.Version.ToString() -ne $version -or $fileInfo.FileVersion -ne $version -or $fileInfo.ProductVersion -ne $version) {
        throw '程序集、文件或产品版本与项目版本不一致。'
    }
    $reader = New-Object IO.BinaryReader([IO.File]::OpenRead($executable))
    try {
        $reader.BaseStream.Position = 0x3c
        $reader.BaseStream.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne $expectedMachine) {
            throw "输出文件不是 $Architecture PE。"
        }
    }
    finally { $reader.Dispose() }

    $requiredFiles = 'UsbTraySharer.exe.config', 'readme.md', 'Install-Usbipd.ps1', 'install-usbipd.cmd', 'install-usbip-client.cmd'
    foreach ($relative in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $buildDirectory $relative) -PathType Leaf)) {
            throw "发布文件缺失：$relative"
        }
    }

    # 精简 SHA256SUMS.txt 仅保留当前架构条目（Lite 模式保留驱动期望哈希供在线下载校验）
    $packageRoot = Join-Path $buildDirectory 'packages'
    $sumsPath = Join-Path $packageRoot 'SHA256SUMS.txt'
    $filteredLines = @()
    $verifiedFiles = 0
    foreach ($line in Get-Content -LiteralPath $sumsPath) {
        if ($line -notmatch '^([0-9a-fA-F]{64})\s+\*?(.+)$') { throw "无效的组件校验条目：$line" }
        $expected = $Matches[1]
        $relative = $Matches[2].Trim()
        $otherArch = if ($Architecture -eq 'x64') { 'arm64' } else { 'x64' }
        if ($relative -match "(^|/)$otherArch/" -or $relative -match "[-_]$otherArch\.(exe|msi)$") {
            continue
        }

        $filteredLines += "$expected *$relative"
        $fullPath = Join-Path $packageRoot $relative
        $isDriverInstaller = $relative -match '\.(msi|exe)$' -and $relative -notlike 'easytier/*'
        if ($Mode -eq 'Lite' -and $isDriverInstaller) {
            if (Test-Path -LiteralPath $fullPath) {
                throw "Lite 模式不应包含驱动离线包：$relative"
            }
            continue
        }
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
            throw "组件文件缺失：$relative"
        }
        if ((Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash -ne $expected) {
            throw "组件校验失败：$relative"
        }
        $verifiedFiles++
    }
    [IO.File]::WriteAllLines($sumsPath, [string[]]$filteredLines, (New-Object Text.UTF8Encoding $false))

    # 确认目录内不存在其他架构残留文件
    $otherArchName = if ($Architecture -eq 'x64') { 'arm64' } else { 'x64' }
    $stray = Get-ChildItem -LiteralPath $packageRoot -Recurse -File | Where-Object {
        $_.FullName -match "\\$otherArchName\\" -or $_.Name -match "[-_]$otherArchName\.(exe|msi)$"
    }
    if ($stray) { throw "检测到非目标架构文件残留：$($stray[0].Name)" }

    $archive = Join-Path $OutputDirectory "UsbTraySharer-$version-win-$Architecture$suffix.zip"
    Compress-Archive -Path (Join-Path $buildDirectory '*') -DestinationPath $archive -CompressionLevel Optimal -Force
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksum = "$archive.sha256"
    [IO.File]::WriteAllText($checksum, "$hash *$([IO.Path]::GetFileName($archive))`n", (New-Object Text.UTF8Encoding $false))

    $sizeMB = [math]::Round((Get-Item -LiteralPath $archive).Length / 1MB, 2)
    Write-Host "已验证 [$Mode]：$Architecture；版本 $version；校验 $verifiedFiles 个本地组件；压缩包 $sizeMB MB。"
    Write-Host "发布包：$archive"
    Write-Host "校验文件：$checksum"
    }
    finally {
        if (Test-Path -LiteralPath $buildDirectory) {
            Remove-Item -LiteralPath $buildDirectory -Recurse -Force -ErrorAction SilentlyContinue
        }
        $buildParent = Join-Path $OutputDirectory 'build'
        if ((Test-Path -LiteralPath $buildParent) -and @(Get-ChildItem -LiteralPath $buildParent -Force).Count -eq 0) {
            Remove-Item -LiteralPath $buildParent -Force -ErrorAction SilentlyContinue
        }
    }
}

$modes = if ($PackageMode -eq 'Both') { @('Offline', 'Lite') } else { @($PackageMode) }
foreach ($m in $modes) {
    Build-OnePackage $m
}
