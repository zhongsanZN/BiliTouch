# 一键发布并启动 BiliTouch v0.4.0 全量 WinUI 3 客户端（x64 自包含便携态）
param(
    [ValidateSet("Debug", "Release")][string]$Configuration = "Release",
    [switch]$BuildOnly,
    [switch]$SmokeTest
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$bundledDotnet = [IO.Path]::GetFullPath((Join-Path $Root '..\.tools\dotnet'))
if (Test-Path -LiteralPath (Join-Path $bundledDotnet 'sdk')) {
    $env:DOTNET_ROOT = $bundledDotnet
    $env:PATH = $bundledDotnet + [IO.Path]::PathSeparator + $env:PATH
}
Remove-Item Env:\NUGET_PACKAGES -ErrorAction SilentlyContinue

$proj = Join-Path $Root "BiliTouch.WinUI\BiliTouch.WinUI.csproj"
$pubDir = Join-Path $Root "artifacts\winui-poc-x64"
if (Test-Path $pubDir) { Remove-Item $pubDir -Recurse -Force }
dotnet publish $proj -c $Configuration -p:Platform=x64 -r win-x64 --self-contained true -o $pubDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 裁剪非中英 MUI 本地化资源子目录，减小体积
Get-ChildItem $pubDir -Directory | Where-Object {
    $_.Name -match '^[a-z]{2}(-[A-Za-z]{2,4})?$' -and $_.Name -notin @('zh-CN','zh-Hans','zh-TW','en-US','en')
} | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

if ($BuildOnly) { exit 0 }

$exe = Join-Path $pubDir "BiliTouch.exe"
if ($SmokeTest) {
    $report = Join-Path $Root "artifacts\winui-poc-smoke.json"
    $p = Start-Process -FilePath $exe -ArgumentList "--poc-smoke --report `"$report`"" -WorkingDirectory $pubDir -Wait -PassThru
    if (Test-Path $report) { Get-Content $report }
    exit $p.ExitCode
}

Start-Process -FilePath $exe -WorkingDirectory $pubDir
