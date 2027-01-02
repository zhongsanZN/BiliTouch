# BiliTouch v0.4.0+ (WinUI 3 + libmpv D3D11 + Win2D) 双架构发布脚本（x64 + ARM64）
#
# 默认同时构建 Windows x64（Intel/AMD）与 Windows ARM64（ARM 版 Surface 等设备）：
#   1) 便携版(zip): 自包含 .NET 10 + Windows App SDK + 对应架构 libmpv（系统需有 VC++ 运行库）
#      · Publish\BiliTouch-<ver>-portable.zip         (x64)
#      · Publish\BiliTouch-<ver>-portable-arm64.zip   (ARM64)
#   2) 安装器(setup.exe): 自包含 .NET 10 + Windows App SDK + 对应架构 libmpv
#      配 Publish\installer-v04.iss 打 Inno 安装包（保留相同 AppId，支持 v0.3.x 无缝直升与回退）：
#      · Publish\BiliTouch-<ver>-setup.exe            (x64)
#      · Publish\BiliTouch-<ver>-setup-arm64.exe      (ARM64)
#
# 用法(在仓库根目录):
#   powershell -ExecutionPolicy Bypass -File 发布.ps1 [-Version 0.4.0] [-Arch all|x64|arm64]
param(
    [string]$Version = "",
    [string]$Configuration = "Release",
    [ValidateSet("all", "x64", "arm64")][string]$Arch = "all",
    [switch]$KeepStaging,
    [switch]$SkipPortable
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$CsprojPath = Join-Path $Root "BiliTouch.WinUI\BiliTouch.WinUI.csproj"
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = ([xml](Get-Content $CsprojPath -Raw)).Project.PropertyGroup |
               ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "无法从 $CsprojPath 读取 <Version>，请显式传入 -Version"
    }
    $Version = $Version.Trim()
}

# 优先使用项目配套 .NET 10 SDK，并清空 NUGET_PACKAGES 以使用含 WinAppSDK/Win2D 的默认缓存
$bundledDotnetRoot = [IO.Path]::GetFullPath((Join-Path $Root '..\.tools\dotnet'))
if (Test-Path -LiteralPath (Join-Path $bundledDotnetRoot 'sdk')) {
    $env:DOTNET_ROOT = $bundledDotnetRoot
    $env:PATH = $bundledDotnetRoot + [IO.Path]::PathSeparator + $env:PATH
}
Remove-Item Env:\NUGET_PACKAGES -ErrorAction SilentlyContinue

$sdkList = & dotnet --list-sdks
if ($LASTEXITCODE -ne 0 -or !($sdkList -match '^10\.')) {
    throw '构建需要 .NET 10 SDK；仅安装桌面运行时无法构建。'
}

$Out = Join-Path $Root "Publish"
if (-not (Test-Path $Out)) { New-Item -ItemType Directory -Path $Out -Force | Out-Null }

# Setup is a required deliverable, not a manual follow-up.
$isccCandidates = @((Join-Path $Root '..\.tools\inno612\app\ISCC.exe'), "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe")
$iscc = $isccCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$iscc) { $iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source }
if (!$iscc) { throw "找不到 Inno Setup 编译器，不能将本次发布标记为完成" }

function Get-PeMachine([string]$filePath) {
    $fs = [IO.File]::OpenRead($filePath)
    try {
        $br = New-Object IO.BinaryReader($fs)
        if ($br.ReadUInt16() -ne 0x5A4D) { throw "非 PE 文件: $filePath" }
        $fs.Seek(0x3C, [IO.SeekOrigin]::Begin) | Out-Null
        $peOffset = $br.ReadInt32()
        $fs.Seek($peOffset, [IO.SeekOrigin]::Begin) | Out-Null
        if ($br.ReadUInt32() -ne 0x00004550) { throw "PE 头签名无效: $filePath" }
        return $br.ReadUInt16()
    } finally {
        $fs.Dispose()
    }
}

function Trim-UnusedLocales([string]$dir) {
    Get-ChildItem $dir -Directory | Where-Object {
        $_.Name -match '^[a-z]{2}(-[A-Za-z]{2,4})?$' -and $_.Name -notin @('zh-CN','zh-Hans','zh-TW','en-US','en')
    } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}

$targetArchs = if ($Arch -eq "all") { @("x64", "arm64") } else { @($Arch) }
$fileVersion = ($Version -replace '-.*$', '') + '.0'
$deliverables = @()

foreach ($currentArch in $targetArchs) {
    $rid = "win-$currentArch"
    $otherRid = if ($currentArch -eq "arm64") { "win-x64" } else { "win-arm64" }
    $platformProp = if ($currentArch -eq "arm64") { "ARM64" } else { "x64" }
    $expectedMachine = if ($currentArch -eq "arm64") { 0xAA64 } else { 0x8664 }
    $archSuffix = if ($currentArch -eq "arm64") { "-arm64" } else { "" }

    $PortableDirName = "BiliTouch-v04-便携版$archSuffix"
    $InstallerDirName = "BiliTouch-v04-files$archSuffix"
    $PortableDir = Join-Path $Out $PortableDirName
    $InstallerDir = Join-Path $Out $InstallerDirName

    Write-Host ""
    Write-Host "================ 构建目标: $rid (WinUI 3 v$Version) ================"

    foreach ($dir in @($PortableDir, $InstallerDir)) {
        $resolved = [IO.Path]::GetFullPath($dir)
        $publishRoot = [IO.Path]::GetFullPath($Out)
        if ([IO.Path]::GetDirectoryName($resolved) -ne $publishRoot -or
            [IO.Path]::GetFileName($resolved) -notin @($PortableDirName, $InstallerDirName)) {
            throw "拒绝清理超出发布目录的路径: $resolved"
        }
        if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
    }

    Write-Host "== 1/5 [$rid] 准备离线安装所需的 Microsoft VC++ 运行库 =="
    $vcDir = Join-Path $Out "redist"
    New-Item -Path $vcDir -ItemType Directory -Force | Out-Null
    $vcFile = Join-Path $vcDir "vc_redist.$currentArch.exe"
    if (!(Test-Path -LiteralPath $vcFile)) {
        $vcUrl = "https://aka.ms/vs/17/release/vc_redist.$currentArch.exe"
        Invoke-WebRequest -UseBasicParsing -Uri $vcUrl -OutFile $vcFile -TimeoutSec 120
    }
    $sig = Get-AuthenticodeSignature -LiteralPath $vcFile
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch '(^|, )CN=Microsoft Corporation(,|$)') {
        throw "VC++ 运行库的 Microsoft 签名未通过验证，请检查 $vcFile"
    }

    & (Join-Path $Root 'tools/Prepare-VulkanLoader.ps1') -Arch $currentArch
    Write-Host "== 2/5 [$rid] 生成安装器与便携版共用的自包含文件 =="
    dotnet publish $CsprojPath -c $Configuration -p:Platform=$platformProp -p:Optimize=true -p:Version=$Version `
        -r $rid --self-contained true -p:PublishSingleFile=false -o $InstallerDir
    if ($LASTEXITCODE -ne 0) { throw "[$rid] 安装器载荷发布失败" }
    Trim-UnusedLocales $InstallerDir
    if (!$SkipPortable -and $KeepStaging) {
        Copy-Item -LiteralPath $InstallerDir -Destination $PortableDir -Recurse
    }

    Write-Host "== 3/5 [$rid] 校验 libmpv、.NET、WinAppSDK 与 PE 架构头 =="
    $payloadsToCheck = @($InstallerDir)
    foreach ($payload in $payloadsToCheck) {
        $mpvPath = Join-Path $payload "libmpv\$rid\libmpv-2.dll"
        $loader = Join-Path $payload "libmpv\$rid\vulkan-1.dll"
        foreach ($part in @('vulkan-1.dll', 'VulkanRT-License.txt')) {
            $installed = Join-Path $payload "libmpv\$rid\$part"
            $original = Join-Path $Root "..\.tools\libmpv\$rid\$part"
            if (!(Test-Path -LiteralPath $installed) -or (Get-FileHash $installed).Hash -ne (Get-FileHash $original).Hash) {
                throw "播放器依赖缺失或不匹配 $installed"
            }
        }
        if (!(Test-Path -LiteralPath $mpvPath)) {
            throw "发布包缺少原生播放引擎: $mpvPath"
        }
        if (Test-Path -LiteralPath (Join-Path $payload "libmpv\$otherRid")) {
            throw "发布包混入了跨架构 libmpv 目录: $payload / libmpv\$otherRid"
        }
        $winuiDll = Join-Path $payload "Microsoft.ui.xaml.dll"
        if (!(Test-Path -LiteralPath $winuiDll)) {
            throw "发布包缺少自包含 Windows App SDK 核心库: $winuiDll"
        }
        foreach ($requiredAsset in @(
            'Assets\app.ico',
            'Assets\Skins\StarParty\head_bg.png',
            'Assets\Skins\PhantomBladeZero\HomeLogo.xaml',
            'Assets\Skins\HonkaiStarRail\head_bg.jpg',
            'Assets\Audio\PhantomBladeZero\like.wav'
        )) {
            if (!(Test-Path -LiteralPath (Join-Path $payload $requiredAsset))) {
                throw "发布包缺少必需资源文件: $payload / $requiredAsset"
            }
        }
        foreach ($bin in @((Join-Path $payload 'BiliTouch.exe'), (Join-Path $payload 'hostfxr.dll'), (Join-Path $payload 'coreclr.dll'), $mpvPath, $loader, $winuiDll)) {
            $machine = Get-PeMachine $bin
            if ($machine -ne $expectedMachine) {
                throw ("PE 架构不匹配: $bin 期望 0x{0:X4}，实际 0x{1:X4}" -f $expectedMachine, $machine)
            }
        }
    }

    Write-Host "== 4/5 [$rid] 提回 Medium 完整性 =="
    icacls $Out /setintegritylevel Medium /T /C | Out-Null

    Write-Host "== 5/5 [$rid] 打包便携版与编译安装器 =="
    $zipName = "BiliTouch-$Version-portable$archSuffix.zip"
    $setupName = "BiliTouch-$Version-setup$archSuffix.exe"
    $zip = Join-Path $Out $zipName
    if (-not $SkipPortable) {
        if (Test-Path $zip) { Remove-Item $zip }
        Compress-Archive -Path (Join-Path $InstallerDir "*") -DestinationPath $zip
    }

    $setupStage = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('BiliTouch-build\' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $setupStage -Force | Out-Null
    try {
        & $iscc ("/DMySourceDir=" + $InstallerDir) ("/DMyAppVersion=" + $Version) ("/DMyFileVersion=" + $fileVersion) ("/DMyArch=" + $currentArch) ("/DMyAppExeName=BiliTouch.exe") ("/O" + $setupStage) (Join-Path $Root 'Publish\installer-v04.iss')
        if ($LASTEXITCODE -ne 0) { throw "[$rid] $setupName 编译失败" }
        Copy-Item -LiteralPath (Join-Path $setupStage $setupName) -Destination $Out -Force
    } finally {
        $stagedSetup = Join-Path $setupStage $setupName
        if (Test-Path -LiteralPath $stagedSetup) { Remove-Item -LiteralPath $stagedSetup -Force }
        if (!(Get-ChildItem -LiteralPath $setupStage -Force | Select-Object -First 1)) { Remove-Item -LiteralPath $setupStage }
    }

    if (-not $KeepStaging) {
        foreach ($stageDir in @($PortableDir, $InstallerDir)) {
            if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
        }
    }
    $deliverables += [PSCustomObject]@{ Arch = $currentArch; Setup = (Join-Path $Out $setupName); Zip = $(if ($SkipPortable) { "(跳过)" } else { $zip }) }
}

Write-Host ""
Write-Host "完成（v$Version 双架构产物清单）:"
foreach ($item in $deliverables) {
    $setupInfo = Get-Item $item.Setup
    $sha = (Get-FileHash $item.Setup -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host ("  [{0}] 安装器     : {1} ({2:F1} MB, sha256={3})" -f $item.Arch, $item.Setup, ($setupInfo.Length / 1MB), $sha.Substring(0, 16))
    Write-Host ("  [{0}] 便携版 zip : {1}" -f $item.Arch, $item.Zip)
}
