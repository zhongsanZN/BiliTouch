# libmpv 静态导入 vulkan-1.dll，即使视频渲染使用 D3D11。只提取应用私有文件。
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet("x64", "arm64")][string]$Arch)
$ErrorActionPreference = 'Stop'
$version = '1.4.370.0'
# LunarG https://vulkan.lunarg.com/sdk/files.json 中两个 Runtime zip 的 SHA-256
if ($Arch -eq 'arm64') {
    $platform = 'warm'
    $inner = ''
    $hash = '9bac3ce4cee2c0e2b867dcd801601eb33e21e1db1926dd7013fb7ec2d5880d3a'
} else {
    $platform = 'windows'
    $inner = 'x64/'
    $hash = 'c6da9e9a9cd77302e93fa4d1c5e1bbe7587abad80108d5dbebebe0d9ee9dd82f'
}
$tools = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\.tools'))
$dest = Join-Path $tools "libmpv\win-$Arch"
$base = "VulkanRT-$($Arch.ToUpperInvariant())-$version-Components"
$cache = Join-Path $tools 'vulkan'
New-Item -ItemType Directory -Force -Path $cache,$dest | Out-Null
$file = Join-Path $cache "$base.zip"
if (!(Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file).Hash -ne $hash) {
    Invoke-WebRequest -UseBasicParsing -Uri "https://sdk.lunarg.com/sdk/download/$version/$platform/$base.zip" -OutFile $file -TimeoutSec 120
}
if ((Get-FileHash -LiteralPath $file).Hash -ne $hash) { throw "Vulkan Runtime SHA-256 校验失败 $file" }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($file)
try {
    foreach ($part in @(($inner + 'vulkan-1.dll'), 'VulkanRT-License.txt')) {
        $entry = $zip.GetEntry("$base/$part")
        if (!$entry) { throw "Vulkan 组件缺失 $part" }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $dest $entry.Name), $true)
    }
} finally { $zip.Dispose() }
