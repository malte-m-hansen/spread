<#
  Read-only performance probe for a running Spread. It starts, stops or changes nothing.
  Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File tools\perf-probe.ps1 [-Seconds 30] [-Samples 3]

  Reports, for the newest running "dotnet ... Spread.dll":
    - working set / private memory / peak working set, threads, handles, GDI and USER objects
    - CPU used by the process during each idle sample (as % of one core)
    - context switches per second (how often the process wakes up), total and for the busiest threads
  Leave the PC alone while it samples (do not move the mouse) to measure the idle cost.
#>
param([int]$Seconds = 30, [int]$Samples = 3)

Add-Type -TypeDefinition 'using System;using System.Runtime.InteropServices;public static class SpreadProbeNative{[DllImport("user32.dll")]public static extern uint GetGuiResources(IntPtr h,uint flags);}'

$procs = Get-CimInstance Win32_Process -Filter "name='dotnet.exe'" |
  Where-Object { $_.CommandLine -like '*Spread.dll*' -and $_.CommandLine -notlike '*-test*' } |
  Sort-Object CreationDate -Descending
if (-not $procs) { 'No running Spread found.'; return }
$id = @($procs)[0].ProcessId
$p = Get-Process -Id $id
'Spread pid {0}, started {1} (up {2:N0} min), {3} logical cores' -f $id, $p.StartTime.ToString('yyyy-MM-dd HH:mm'), ((Get-Date) - $p.StartTime).TotalMinutes, [Environment]::ProcessorCount
'build: ' + ((@($procs)[0].CommandLine) -replace '^.*?bin[\\/]', 'bin\' -replace '[\\/]Spread\.dll.*$', '')

$results = @()
for ($i = 1; $i -le $Samples; $i++) {
  $a = Get-Process -Id $id; $t0 = Get-Date; $cpu0 = $a.TotalProcessorTime
  Start-Sleep -Seconds $Seconds
  $b = Get-Process -Id $id; $secs = ((Get-Date) - $t0).TotalSeconds
  $cpuPct = 100 * ($b.TotalProcessorTime - $cpu0).TotalSeconds / $secs
  $threads = @(Get-CimInstance Win32_PerfFormattedData_PerfProc_Thread -Filter "IDProcess=$id")
  $switches = ($threads | Measure-Object ContextSwitchesPersec -Sum).Sum
  $top = ($threads | Sort-Object ContextSwitchesPersec -Descending | Select-Object -First 3 | ForEach-Object { '{0}/s' -f $_.ContextSwitchesPersec }) -join ', '
  'sample {0}: cpu {1:N2}% of one core   switches/s {2} (busiest threads: {3})   working set {4:N0} MB   private {5:N0} MB' -f $i, $cpuPct, $switches, $top, ($b.WorkingSet64 / 1MB), ($b.PrivateMemorySize64 / 1MB)
  $results += [pscustomobject]@{ Cpu = $cpuPct; Switches = $switches }
}
$b = Get-Process -Id $id
'--- summary'
'average cpu {0:N2}% of one core, average switches/s {1:N0}' -f ($results | Measure-Object Cpu -Average).Average, ($results | Measure-Object Switches -Average).Average
'working set {0:N0} MB, private {1:N0} MB, peak working set {2:N0} MB, threads {3}, handles {4}' -f ($b.WorkingSet64 / 1MB), ($b.PrivateMemorySize64 / 1MB), ($b.PeakWorkingSet64 / 1MB), $b.Threads.Count, $b.HandleCount
'GDI objects {0}, USER objects {1}' -f [SpreadProbeNative]::GetGuiResources($b.Handle, 0), [SpreadProbeNative]::GetGuiResources($b.Handle, 1)
