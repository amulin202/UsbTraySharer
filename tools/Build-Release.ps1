<#
.SYNOPSIS
    构建、校验并打包 x64 Release，输出 ZIP 和 SHA-256 校验文件。
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\Build-Release.ps1
#>
[CmdletBinding()]
param(
    [string]$Tag,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts')
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $projectRoot 'UsbTraySharer.csproj'
[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$version = $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "版本号格式错误：$version" }
if ($Tag -and $Tag -cne "v$version") { throw "标签 $Tag 与项目版本 v$version 不一致。" }
[xml]$manifest = Get-Content -LiteralPath (Join-Path $projectRoot 'app.manifest') -Raw
$manifestVersion = $manifest.SelectSingleNode('/*[local-name()="assembly"]/*[local-name()="assemblyIdentity"]/@version').Value
if ($manifestVersion -ne $version) { throw '应用清单版本与项目版本不一致。' }

$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$buildDirectory = Join-Path $OutputDirectory ('build\win-x64-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $buildDirectory -Force | Out-Null

& dotnet build $projectPath -c Release --nologo --output $buildDirectory `
    '-p:PlatformTarget=x64' '-p:ContinuousIntegrationBuild=true' '-p:DebugType=None' '-p:DebugSymbols=false'
if ($LASTEXITCODE -ne 0) { throw "Release 构建失败，退出码：$LASTEXITCODE" }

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
    if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) { throw '输出文件不是 x64 PE。' }
}
finally { $reader.Dispose() }

$requiredFiles = 'UsbTraySharer.exe.config', 'readme.md', 'Install-Usbipd.ps1', 'install-usbipd.cmd', 'install-usbip-client.cmd'
foreach ($relative in $requiredFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $buildDirectory $relative) -PathType Leaf)) { throw "发布文件缺失：$relative" }
}
$deployRoot = Join-Path $projectRoot 'deploy'
foreach ($source in Get-ChildItem -LiteralPath $deployRoot -File -Recurse) {
    $relative = $source.FullName.Substring($deployRoot.Length + 1)
    $copy = Join-Path $buildDirectory $relative
    if (-not (Test-Path -LiteralPath $copy -PathType Leaf) -or
        (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash) {
        throw "部署文件缺失或内容不一致：$relative"
    }
}
$packageRoot = Join-Path $buildDirectory 'packages'
$packageCount = 0
foreach ($line in Get-Content -LiteralPath (Join-Path $packageRoot 'SHA256SUMS.txt')) {
    if ($line -notmatch '^([0-9a-fA-F]{64})\s+\*?(.+)$') { throw "无效的组件校验条目：$line" }
    $expected = $Matches[1]
    $relative = $Matches[2]
    if ((Get-FileHash -LiteralPath (Join-Path $packageRoot $relative) -Algorithm SHA256).Hash -ne $expected) {
        throw "组件校验失败：$relative"
    }
    $packageCount++
}

$archive = Join-Path $OutputDirectory "UsbTraySharer-$version-win-x64.zip"
Compress-Archive -Path (Join-Path $buildDirectory '*') -DestinationPath $archive -CompressionLevel Optimal -Force
$hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
$checksum = "$archive.sha256"
[IO.File]::WriteAllText($checksum, "$hash *$([IO.Path]::GetFileName($archive))`n", (New-Object Text.UTF8Encoding $false))
Write-Host "已验证：x64；版本 $version；$packageCount 个组件校验条目。"
Write-Host "发布包：$archive"
Write-Host "校验文件：$checksum"
