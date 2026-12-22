[CmdletBinding()]
param([ValidateSet("all","x64","arm64")][string]$Arch = "all", [switch]$Working)
& (Join-Path $PSScriptRoot "../../发布全平台.ps1") -Arch $Arch -LinuxOnly -Working:$Working
