param([int]$Runs=30,[int]$IdleSeconds=3)
$ErrorActionPreference='Stop'
$base = Join-Path $PSScriptRoot '../artifacts/bench'
foreach ($i in 1..$Runs) {
    foreach ($stack in 'WinUI','Wpf','Avalonia') {
        $env:AL_PROBE = Join-Path $base "$stack-$i-$PID.txt"
        $p = Start-Process (Join-Path $base "$stack/Bench.$stack.exe") -PassThru
        try {
            $timer = [Diagnostics.Stopwatch]::StartNew()
            while (!(Test-Path $env:AL_PROBE) -and !$p.HasExited -and $timer.Elapsed.TotalSeconds -lt 15) { Start-Sleep -Milliseconds 30 }
            if (!(Test-Path $env:AL_PROBE)) { throw "Не запустился $stack ($($p.ExitCode))" }
            Start-Sleep -Milliseconds 2400
            $p.Refresh()
            $cpu = $p.TotalProcessorTime
            Start-Sleep -Seconds $IdleSeconds
            $p.Refresh()
            [pscustomobject]@{
                Stack=$stack
                Run=$i
                LoadedMs=[int](Get-Content $env:AL_PROBE)
                PrivateMiB=[math]::Round($p.PrivateMemorySize64 / 1MB,1)
                WorkingMiB=[math]::Round($p.WorkingSet64 / 1MB,1)
                CPUPercent=[math]::Round(($p.TotalProcessorTime-$cpu).TotalSeconds * 100 / $IdleSeconds / [Environment]::ProcessorCount,3)
            } | Export-Csv (Join-Path $base "report-$PID.csv") -Append
        } finally {
            if (!$p.HasExited) { [void]$p.CloseMainWindow(); if (!$p.WaitForExit(2000)) { $p.Kill() } }
            $p.Dispose()
            Remove-Item Env:AL_PROBE
        }
    }
}
