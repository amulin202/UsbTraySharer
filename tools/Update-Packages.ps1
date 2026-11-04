<#
.SYNOPSIS
    【开发者用】下载并校验随程序分发的离线安装包，写入 deploy\packages\ 与 SHA256SUMS.txt。

.DESCRIPTION
    只在需要升级 usbipd-win / usbip-win2 版本时运行；最终用户的安装过程完全离线，不会调用本脚本。
    每个安装包都要求：GitHub 提供的 SHA-256 摘要一致（有摘要时）且 Authenticode 签名有效。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\Update-Packages.ps1
#>
[CmdletBinding()]
param(
    [string]$OutDir = (Join-Path $PSScriptRoot '..\deploy\packages'),
    [string[]]$Architectures = @('x64', 'arm64')
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
if (-not (Get-Command Get-AuthenticodeSignature -ErrorAction SilentlyContinue)) {
    Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security')
}

$headers = @{ 'User-Agent' = 'UsbTraySharer-PackageUpdater'; 'Accept' = 'application/vnd.github+json' }
$sources = @(
    @{ Repo = 'dorssel/usbipd-win';  Pattern = { param($a) "^usbipd-win_[\d\.]+_$a\.msi$" } }
    @{ Repo = 'vadimgrn/usbip-win2'; Pattern = { param($a) "^USBip-[\d\.]+-$a\.exe$" } }
)

function Get-LatestRelease([string]$Repo) {
    # 返回 @{ Tag; Assets = @(@{ name; url; digest }) }；API 限流时改从发布页获取（无摘要）
    try {
        $r = Invoke-RestMethod "https://api.github.com/repos/$Repo/releases/latest" -Headers $headers
        return @{ Tag = $r.tag_name; Assets = @($r.assets | ForEach-Object {
            @{ name = $_.name; url = $_.browser_download_url
               digest = if ($_.PSObject.Properties['digest']) { $_.digest } else { $null } } }) }
    }
    catch {
        Write-Host "  GitHub API 不可用，改从发布页获取（仅靠签名校验）" -ForegroundColor Yellow
    }
    $request = [Net.WebRequest]::Create("https://github.com/$Repo/releases/latest")
    $request.AllowAutoRedirect = $false
    $request.UserAgent = $headers['User-Agent']
    $response = $request.GetResponse()
    try { $location = $response.Headers['Location'] } finally { $response.Close() }
    if ($location -notmatch '/releases/tag/(.+)$') { throw "无法获取 $Repo 的最新版本。" }
    $tag = [Uri]::UnescapeDataString($Matches[1])
    $html = (Invoke-WebRequest "https://github.com/$Repo/releases/expanded_assets/$tag" -UseBasicParsing -Headers $headers).Content
    $assets = @([regex]::Matches($html, 'href="(/[^"]+/releases/download/[^"]+)"') | ForEach-Object {
        $path = $_.Groups[1].Value
        @{ name = [Uri]::UnescapeDataString(($path -split '/')[-1]); url = "https://github.com$path"; digest = $null }
    })
    return @{ Tag = $tag; Assets = $assets }
}

function Get-Sha256([string]$Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($Path)
    try { ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant() }
    finally { $stream.Dispose(); $sha.Dispose() }
}

$OutDir = [IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$keep = @()

foreach ($source in $sources) {
    $release = Get-LatestRelease $source.Repo
    Write-Host "$($source.Repo) $($release.Tag)" -ForegroundColor Cyan

    foreach ($arch in $Architectures) {
        $pattern = & $source.Pattern $arch
        $asset = $release.Assets | Where-Object { $_.name -match $pattern } | Select-Object -First 1
        if (-not $asset) { throw "$($source.Repo) $($release.Tag) 没有 $arch 安装包。" }

        $file = Join-Path $OutDir $asset.name
        if (-not (Test-Path $file)) {
            Write-Host "  下载 $($asset.name)"
            Invoke-WebRequest $asset.url -OutFile $file -UseBasicParsing -Headers $headers
        }

        $hash = Get-Sha256 $file
        if ($asset.digest -like 'sha256:*' -and $hash -ne $asset.digest.Substring(7).ToLowerInvariant()) {
            Remove-Item $file -Force
            throw "$($asset.name) SHA-256 与 GitHub 摘要不一致。"
        }
        $sig = Get-AuthenticodeSignature $file
        if ($sig.Status -ne 'Valid') { throw "$($asset.name) 签名无效：$($sig.Status)" }

        Write-Host "  OK $($asset.name)  $hash" -ForegroundColor Green
        $keep += [pscustomobject]@{ Name = $asset.name; Hash = $hash }
    }
}

# ---------------------------------------------------------------- EasyTier（跨网络连接）
# 发布包是 zip 且 exe 无数字签名：只核对 zip 的 GitHub 摘要（有时），
# 解压出 --no-tun 模式需要的最小文件集，逐个写入 SHA256SUMS，程序启动前按清单校验。
$etFiles = 'easytier-core.exe', 'easytier-cli.exe', 'Packet.dll'
$etRoot = Join-Path $OutDir 'easytier'
$release = Get-LatestRelease 'EasyTier/EasyTier'
Write-Host "EasyTier/EasyTier $($release.Tag)" -ForegroundColor Cyan
if (Test-Path $etRoot) { Remove-Item $etRoot -Recurse -Force }

foreach ($arch in $Architectures) {
    $zipArch = if ($arch -eq 'x64') { 'x86_64' } else { $arch }
    $asset = $release.Assets | Where-Object { $_.name -match "^easytier-windows-$zipArch-v[\d\.]+\.zip$" } | Select-Object -First 1
    if (-not $asset) { throw "EasyTier $($release.Tag) 没有 $arch 包。" }

    $zip = Join-Path ([IO.Path]::GetTempPath()) $asset.name
    Write-Host "  下载 $($asset.name)"
    Invoke-WebRequest $asset.url -OutFile $zip -UseBasicParsing -Headers $headers
    $zipHash = Get-Sha256 $zip
    if ($asset.digest -like 'sha256:*') {
        if ($zipHash -ne $asset.digest.Substring(7).ToLowerInvariant()) { throw "$($asset.name) SHA-256 与 GitHub 摘要不一致。" }
        Write-Host "  zip 摘要一致 $zipHash" -ForegroundColor Green
    }
    else {
        Write-Host "  无 GitHub 摘要可比对，zip SHA-256：$zipHash（请人工核对）" -ForegroundColor Yellow
    }

    $extract = Join-Path ([IO.Path]::GetTempPath()) "easytier-$arch-extract"
    if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $extract)

    $target = Join-Path $etRoot $arch
    New-Item -ItemType Directory -Force -Path $target | Out-Null
    foreach ($name in $etFiles) {
        $source = Get-ChildItem $extract -Recurse -File -Filter $name | Select-Object -First 1
        if (-not $source) { throw "EasyTier $arch 包中缺少 $name。" }
        Copy-Item $source.FullName (Join-Path $target $name)
        $hash = Get-Sha256 (Join-Path $target $name)
        Write-Host "  OK easytier/$arch/$name  $hash" -ForegroundColor Green
        $keep += [pscustomobject]@{ Name = "easytier/$arch/$name"; Hash = $hash }
    }
    Remove-Item $zip, $extract -Recurse -Force
}

# 删除旧版本安装包，写入校验清单（sha256sum 格式）
Get-ChildItem $OutDir -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' -and $_.Name -notin $keep.Name } |
    ForEach-Object { Write-Host "  删除旧包 $($_.Name)"; Remove-Item $_.FullName -Force }
$lines = $keep | Sort-Object Name | ForEach-Object { "$($_.Hash) *$($_.Name)" }
[IO.File]::WriteAllLines((Join-Path $OutDir 'SHA256SUMS.txt'), [string[]]$lines, (New-Object Text.UTF8Encoding $false))
Write-Host "已更新 $OutDir" -ForegroundColor Green
