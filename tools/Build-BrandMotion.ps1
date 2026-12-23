# Compile the supplied GIF animations into small, seekable UI sprite sheets.
# Windows / PowerShell 7. Rebuilding the app does not need the originals.
param([Parameter(Mandatory)][string]$Source,
      [string]$Destination = (Join-Path $PSScriptRoot '..\BiliTouch\Assets\BrandMotion'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$clips = [ordered]@{
    Peek   = 'CoffeeBean_冒泡 1'
    Pat    = 'CoffeeBean_摸头'
    Shy    = 'CoffeeBean_害羞 1'
    Mute   = 'CoffeeBean_静音 1'
    Record = 'CoffeeBean_记录 2'
    Like   = 'CoffeeBean_点赞'
    Dislike = 'CoffeeBean_反向点赞'
    Money  = 'CoffeeBean_钱'
    Ten    = 'CoffeeBean_得分(10分)'
    Arrive = '中三_到达'
    Lunch  = 'CoffeeBean_馋(筷子)'
    Drink  = 'CoffeeBean_喝(饮料杯)'
    Cheer  = 'CoffeeBean_荧光棒 2'
    Rose   = 'CoffeeBean_玫瑰'
    Smile  = 'CoffeeBean_笑'
    Sweat  = '中三_汗'
    Sleep  = 'CoffeeBean_睡觉(普通)'
    Typing = 'CoffeeBean_打字(普通)'
}
$files = Get-ChildItem -LiteralPath $Source -Filter '*.gif' -File
$null = [IO.Directory]::CreateDirectory($Destination)
$cell = 126
$cols = 8
foreach ($pair in $clips.GetEnumerator()) {
    $match = @($files | Where-Object { $_.BaseName.StartsWith($pair.Value + '_') })
    if ($match.Count -ne 1) { throw "Expected exactly one animation for $($pair.Value)" }
    $image = [Drawing.Image]::FromFile($match[0].FullName)
    try {
        $dimension = [Drawing.Imaging.FrameDimension]::Time
        $frames = $image.GetFrameCount($dimension)
        $delays = $image.GetPropertyItem(0x5100).Value
        if ($frames -gt 96 -or $image.Width -ne $image.Height) { throw "Unsupported GIF layout" }
        $sheet = [Drawing.Bitmap]::new($cell*$cols,$cell*[Math]::Ceiling($frames/$cols))
        $g = [Drawing.Graphics]::FromImage($sheet)
        try {
            $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::Half
            for ($i = 0; $i -lt $frames; $i++) {
                if ([BitConverter]::ToInt32($delays,$i*4) -ne 3) { throw 'Expected 30ms frames' }
                $null = $image.SelectActiveFrame($dimension,$i)
                $rect = [Drawing.Rectangle]::new(($i%$cols)*$cell,[Math]::Floor($i/$cols)*$cell,$cell,$cell)
                $g.DrawImage($image,$rect,0,0,$image.Width,$image.Height,[Drawing.GraphicsUnit]::Pixel)
            }
            $sheet.Save((Join-Path $Destination ($pair.Key + '.png')),[Drawing.Imaging.ImageFormat]::Png)
            Write-Output "$($pair.Key) $frames frames / $($frames*30) ms"
        } finally { $g.Dispose(); $sheet.Dispose() }
    } finally { $image.Dispose() }
}
