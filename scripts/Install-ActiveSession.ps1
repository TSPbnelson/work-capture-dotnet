<#
.SYNOPSIS
  Install WorkCapture in active-session (broker) mode. v1.10.0+.

.DESCRIPTION
  Replaces the old per-user auto-start (which pinned one agent to a single session and went blind
  on RDP reconnect — the bug audited 2026-11-29) with a LocalSystem BROKER that always runs one
  capture worker in whatever session the user is actually using.

    - Registers ONE scheduled task "WorkCapture Broker": runs WorkCapture.exe --broker as SYSTEM at
      startup, highest privileges, and auto-restarts itself if it ever exits (no separate watchdog).
    - REMOVES the old "WorkCapture AutoStart" / "WorkCapture Watchdog" tasks and the HKCU Run entry,
      so no user-launched instance can run alongside the broker's worker and double-bill (Rule 22).

  Uses Register-ScheduledTask (not schtasks.exe) so arguments pass cleanly — no quoting pitfalls.
  Must run elevated. Run once per VM at upgrade.

  NOTE: WorkCapture.exe is unsigned and the broker does CreateProcessAsUser, which SentinelOne reads
  as suspicious. If S1 blocks it, add an allow/exclusion for C:\WorkCapture\WorkCapture.exe FIRST,
  then re-run this.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\WorkCapture'
)

$ErrorActionPreference = 'Stop'
$Exe = Join-Path $InstallDir 'WorkCapture.exe'
if (-not (Test-Path $Exe)) { throw "WorkCapture.exe not found at $Exe. Copy the 1.10.0 build there first." }

$id = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltinRole]::Administrator)) {
    throw "Run this elevated (Administrator)."
}

$BrokerTN = 'WorkCapture Broker'

Write-Host "== Removing old per-user auto-start (prevents a rogue second worker) ==" -ForegroundColor Cyan
foreach ($tn in @('WorkCapture AutoStart','WorkCapture Watchdog','WorkCapture Broker Watchdog')) {
    Unregister-ScheduledTask -TaskName $tn -Confirm:$false -ErrorAction SilentlyContinue
    Write-Host "  removed task if present: $tn" -ForegroundColor Gray
}
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'WorkCapture' -ErrorAction SilentlyContinue
Write-Host "  removed HKCU Run value: WorkCapture (if present)" -ForegroundColor Gray

Write-Host "== Registering the broker (SYSTEM, self-restarting) ==" -ForegroundColor Cyan
$action    = New-ScheduledTaskAction  -Execute $Exe -Argument '--broker'
$trigger   = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -StartWhenAvailable `
                -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 5) `
                -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $BrokerTN -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings -Force | Out-Null
Write-Host "  registered '$BrokerTN' (SYSTEM, at startup, auto-restart every 5 min on failure)." -ForegroundColor Green

Write-Host "== Starting now ==" -ForegroundColor Cyan
Get-Process WorkCapture -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1
Start-ScheduledTask -TaskName $BrokerTN
Start-Sleep -Seconds 6

$procs = @(Get-Process WorkCapture -ErrorAction SilentlyContinue)
if ($procs.Count -ge 2) {
    Write-Host "  OK: $($procs.Count) WorkCapture processes (broker + worker)." -ForegroundColor Green
} elseif ($procs.Count -eq 1) {
    Write-Host "  Only 1 process so far — broker may still be spawning the worker, or the worker was blocked. Re-check in a few seconds." -ForegroundColor Yellow
} else {
    Write-Host "  NONE running — the broker was blocked from starting (SentinelOne?). Allow $Exe in S1, then re-run." -ForegroundColor Red
}

Write-Host ""
Write-Host "Done. Verify:  Get-Process WorkCapture | Select Id, SessionId" -ForegroundColor Gray
Write-Host "   expect two: SessionId 0 (broker) + your session (worker). Broker log: $InstallDir\logs\broker.log" -ForegroundColor Gray
