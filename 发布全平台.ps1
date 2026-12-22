[CmdletBinding()]
param(
    [ValidateSet("all", "x64", "arm64")][string]$Arch = "all",
    [string]$LinuxRef = "HEAD",
    [switch]$Working,
    [switch]$LinuxOnly,
    [switch]$Check,
    [switch]$Portable
)
$ErrorActionPreference = "Stop"
$pair = Join-Path $PSScriptRoot "tools/linux_pair.py"
$opts = @($pair, "--linux", $LinuxRef, "--arch", $Arch)
if ($Working) { $opts += "--working" }
if ($Check) { $opts += "--check" }
if (-not $Check -and -not $LinuxOnly) {
    & (Join-Path $PSScriptRoot "发布.ps1") -Arch $Arch -SkipPortable:(-not $Portable)
    if ($LASTEXITCODE -ne 0) { throw "Windows 构建失败" }
}
# Linux 工具、工作树与依赖只在 Windows 完成后检查，失败时保留 Windows 产物。
& python -X utf8 @opts
if ($LASTEXITCODE -ne 0) { throw "Linux 校验或构建失败，Windows 产物不受影响" }
