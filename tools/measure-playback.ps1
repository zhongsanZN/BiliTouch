#requires -Version 7.0
# 传入两个发布目录的 exe，按场景先后运行。使用本地静音样片，测试期间避免并行构建。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Candidate,
    [string]$Baseline,
    [ValidateSet('motion','danmaku','cards','wall')][string[]]$Cases = @('motion','danmaku','cards'),
    [string]$IslandClip = "$PSScriptRoot\..\artifacts\domain-silent-90s.mp4",
    [string]$VideoClip = "$PSScriptRoot\..\artifacts\probe-051-silent.mp4",
    [string]$Output = "$PSScriptRoot\..\artifacts\playback-$(Get-Date -Format 'yyyyMMdd-HHmmss-fff')"
)

$ErrorActionPreference = 'Stop'
$apps = [ordered]@{}
if ($Baseline) { $apps.baseline = (Get-Item -LiteralPath $Baseline).FullName }
$apps.candidate = (Get-Item -LiteralPath $Candidate).FullName
if ('motion' -in $Cases) { $IslandClip = (Get-Item -LiteralPath $IslandClip).FullName }
if ('danmaku' -in $Cases) { $VideoClip = (Get-Item -LiteralPath $VideoClip).FullName }
$root = (New-Item -ItemType Directory -Path $Output).FullName

function Get-PlaybackMedian([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    $mid = [int][math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2) { return $sorted[$mid] }
    return ($sorted[$mid-1] + $sorted[$mid]) / 2
}

function Read-PlaybackSummary($Case, $Directory) {
    switch ($Case) {
        motion {
            $rows = Import-Csv -LiteralPath "$Directory\motion.csv"
            foreach ($direction in 'entry','return') {
                $data = @($rows | Where-Object direction -eq $direction)
                if (!$data.Count) { throw "Missing direction $direction in $Directory" }
                [ordered]@{
                    direction = $direction
                    count = $data.Count
                    median_sync_ms = Get-PlaybackMedian $data.sync_ms
                    median_completion_ms = Get-PlaybackMedian $data.completion_ms
                    median_p95_gap_ms = Get-PlaybackMedian $data.p95_gap_ms
                    median_max_gap_ms = Get-PlaybackMedian $data.max_gap_ms
                }
            }
        }
        danmaku {
            $data = Import-Csv -LiteralPath "$Directory\frames.csv"
            if ($data.Count -lt 2) { throw "Incomplete frame data in $Directory" }
            $stalls = [Collections.Generic.List[object]]::new()
            $gaps = for ($i=1; $i -lt $data.Count; $i++) {
                $frame = $data[$i]
                $prev = [double]$data[$i-1].end_ms
                $gap = [double]$frame.end_ms - $prev
                # prepare_ms 包含 mpv 和弹幕绘制，不能把这三列再次相加。
                if ($gap -gt 12.5 -and $null -ne $frame.present_ms) {
                    $stalls.Add([pscustomobject]@{
                        frame = $i
                        gap_ms = [math]::Round($gap,3)
                        between_ms = [math]::Round(([double]$frame.start_ms - $prev),3)
                        lock_ms = $frame.lock_ms
                        prepare_ms = $frame.prepare_ms
                        gate_ms = $frame.gate_ms
                        present_ms = $frame.present_ms
                        mpv_ms = $frame.mpv_ms
                        draw_ms = $frame.draw_ms
                    })
                }
                $gap
            }
            if ($stalls.Count) { $stalls | Export-Csv -LiteralPath "$Directory\stalls.csv" }
            $gaps = @($gaps | Sort-Object)
            $metrics = [ordered]@{
                frames = $data.Count
                median_draw_ms = Get-PlaybackMedian $data.draw_ms
                p95_gap_ms = [math]::Round($gaps[[math]::Ceiling(.95 * $gaps.Count)-1],3)
                max_gap_ms = [math]::Round($gaps[-1],3)
                gaps_above_12_5_ms = @($gaps | Where-Object { $_ -gt 12.5 }).Count
                states = Import-Csv -LiteralPath "$Directory\states.csv"
            }
            if ($null -ne $data[0].present_ms) {
                foreach ($field in 'lock_ms','prepare_ms','gate_ms','present_ms') {
                    $samples = @([double[]]$data.$field | Sort-Object)
                    $metrics["p95_$field"] = $samples[[math]::Ceiling(.95 * $samples.Count)-1]
                }
            }
            if (Test-Path -LiteralPath "$Directory\position.csv") {
                $metrics.position = Import-Csv -LiteralPath "$Directory\position.csv"
            }
            $metrics
        }
        wall { Import-Csv -LiteralPath "$Directory\wall.csv" }
        cards {
            $passes = @(Select-String -LiteralPath "$Directory\cards.txt" -Pattern '^PASS ')
            if (!$passes.Count) { throw "Missing card results in $Directory" }
            @{ passed = $passes.Count }
        }
    }
}

foreach ($case in $Cases) {
    foreach ($name in $apps.Keys) {
        $dir = (New-Item -ItemType Directory -Path "$root\$case-$name").FullName
        $start = [Diagnostics.ProcessStartInfo]::new($apps[$name])
        $start.UseShellExecute = $false
        $start.ArgumentList.Add('--ui-audit')
        $start.ArgumentList.Add($dir)
        foreach ($key in @($start.Environment.Keys)) {
            if ($key -like 'BILITOUCH_*PROBE' -or $key -eq 'BILITOUCH_DM_BENCH') {
                [void]$start.Environment.Remove($key)
            }
        }
        switch ($case) {
            motion {
                $start.Environment['BILITOUCH_ISLAND_PROBE'] = $IslandClip
                $start.Environment['BILITOUCH_MOTION_PROBE'] = '1'
            }
            danmaku { $start.Environment['BILITOUCH_DM_BENCH'] = $VideoClip }
            wall {
                $start.Environment['BILITOUCH_CARD_PROBE'] = '1'
                $start.Environment['BILITOUCH_WALL_PROBE'] = '1'
            }
            cards { $start.Environment['BILITOUCH_CARD_PROBE'] = '1' }
        }
        $process = [Diagnostics.Process]::Start($start)
        try {
            if (!$process.WaitForExit(180000)) {
                $process.Kill()
                throw "Timeout in $dir"
            }
            if ($process.ExitCode -ne 0 -or (Test-Path -LiteralPath "$dir\error.txt")) {
                throw "Audit failed in $dir with exit code $($process.ExitCode)"
            }
        } finally { $process.Dispose() }
        $result = [ordered]@{
            version = (Get-Item -LiteralPath (Join-Path (Split-Path $apps[$name]) 'BiliTouch.dll')).VersionInfo.ProductVersion
            case = $case
            metrics = Read-PlaybackSummary $case $dir
        }
        $result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath "$dir\summary.json"
        Write-Output "$dir\summary.json"
    }
}
