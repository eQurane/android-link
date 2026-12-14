# Run under Windows PowerShell 5.1 for UIAutomationClient.
param(
    [Parameter(Mandatory)][string]$WinUI,
    [Parameter(Mandatory)][string]$Slint,
    [Parameter(Mandatory)][string]$Fake,
    [int]$Runs=3, [int]$Seconds=10
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
# Windows PowerShell 5.1 reads scripts without a BOM in the system code page.
# Spell the navigation label using Unicode code points.
$apps = -join ([char[]](1055,1088,1080,1083,1086,1078,1077,1085,1080,1103))
function Find-Element($window,$name) {
    $condition = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty,$name)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$condition)
}
function Measure-Gui([string]$exe,$label,$iteration) {
    $info=New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName=(Resolve-Path $exe).Path
    $info.UseShellExecute=$false
    $info.Arguments='--test-ui "' + (Resolve-Path $Fake).Path + '"'
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $proc=[Diagnostics.Process]::Start($info)
    try {
        do {
            if ($proc.HasExited -or $watch.Elapsed.TotalSeconds -gt 12) { throw "Window timeout $label" }
            $proc.Refresh()
            if ($proc.MainWindowHandle -ne 0) { break }
            Start-Sleep -Milliseconds 5
        } while ($true)
        $launch=$watch.ElapsedMilliseconds
        Start-Sleep -Milliseconds 1700
        $proc.Refresh()
        $window=[System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
        for ($k=0; $k -lt 15; $k++) {
            $button=Find-Element $window $apps
            if ($button) { break }
            Start-Sleep -Milliseconds 100
        }
        if (!$button) { throw "Apps action missing $label" }
        $proc.Refresh()
        $cpu=$proc.TotalProcessorTime.TotalMilliseconds
        $idle=[Diagnostics.Stopwatch]::StartNew()
        Start-Sleep -Seconds $Seconds
        $proc.Refresh()
        $pct=($proc.TotalProcessorTime.TotalMilliseconds-$cpu)/$idle.Elapsed.TotalMilliseconds*100/[Environment]::ProcessorCount
        $private=$proc.PrivateMemorySize64/1MB
        $ws=$proc.WorkingSet64/1MB
        if ($label -eq 'WinUI') {
            $button.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        } else {
            $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
        Start-Sleep -Milliseconds 1600
        if (!(Find-Element $window 'Telegram')) { throw "List missing $label" }
        $proc.Refresh()
        [pscustomobject]@{Name=$label; Run=$iteration; WindowMs=$launch; PrivateMiB=[math]::Round($private,2);
            WorkingSetMiB=[math]::Round($ws,2); IdleCPU=[math]::Round($pct,4);
            AppsPrivateMiB=[math]::Round($proc.PrivateMemorySize64/1MB,2)}
    } finally {
        if (!$proc.HasExited) {
            $proc.Refresh()
            $null=$proc.CloseMainWindow()
            if (!$proc.WaitForExit(5000)) { $proc.Kill(); Write-Warning "Test window failed to exit $label" }
        }
    }
}
foreach($i in 1..$Runs) {
    Measure-Gui $WinUI 'WinUI' $i
    Measure-Gui $Slint 'Slint' $i
}
