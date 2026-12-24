# Prints GPU usage per engine (3D / VideoDecode / VideoProcessing / Copy ...) for one process,
# for dwm (desktop composition) and for the whole system, plus the CPU usage of the process.
# Usage:  powershell -ExecutionPolicy Bypass -File gpu-engines.ps1 TVTest
#         (process name without .exe; start playback first, do not move the mouse while it runs)
param([Parameter(Mandatory = $true)][string]$Name, [int]$Secs = 10)
$procs = @(Get-Process $Name -ErrorAction SilentlyContinue)
if ($procs.Count -eq 0) { "process not found: $Name"; exit 1 }
$ids = @($procs.Id)
$dwm = @((Get-Process dwm -ErrorAction SilentlyContinue).Id)
$cpuStart = 0.0; foreach ($p in $procs) { $cpuStart += $p.TotalProcessorTime.TotalSeconds }
$sw = [Diagnostics.Stopwatch]::StartNew()
$t = @{}; $d = @{}; $a = @{}; $n = 0
for ($i = 0; $i -lt $Secs; $i++) {
  $s = (Get-Counter '\GPU Engine(*)\Utilization Percentage' -ErrorAction SilentlyContinue).CounterSamples
  foreach ($c in $s) {
    if ($c.CookedValue -le 0) { continue }
    if ($c.InstanceName -notmatch 'pid_(\d+)_.*engtype_(\w+)') { continue }
    $p = [int]$Matches[1]; $e = $Matches[2]
    $a[$e] = [double]$a[$e] + $c.CookedValue
    if ($ids -contains $p) { $t[$e] = [double]$t[$e] + $c.CookedValue }
    elseif ($dwm -contains $p) { $d[$e] = [double]$d[$e] + $c.CookedValue }
  }
  $n++
}
$el = $sw.Elapsed.TotalSeconds
$cpuEnd = 0.0; foreach ($p in $procs) { $p.Refresh(); $cpuEnd += $p.TotalProcessorTime.TotalSeconds }
function Fmt($h) { if ($h.Count -eq 0) { return '(none)' }; ($h.Keys | Sort-Object | ForEach-Object { "{0}={1:N1}%" -f $_, ($h[$_] / $n) }) -join '  ' }
"[$Name]  " + (Fmt $t)
"[dwm]  " + (Fmt $d)
"[all processes]  " + (Fmt $a)
"[$Name] CPU = {0:N1}% of one core, {1:N1}% of all {2} cores" -f (($cpuEnd - $cpuStart) / $el * 100), (($cpuEnd - $cpuStart) / $el * 100 / [Environment]::ProcessorCount), [Environment]::ProcessorCount
