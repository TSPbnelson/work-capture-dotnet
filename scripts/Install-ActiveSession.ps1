<#
.SYNOPSIS
  Install WorkCapture in active-session (broker) mode. v1.10.0+.

.DESCRIPTION
  Replaces the old per-user auto-start (which pinned one agent to a single session and went blind
  on RDP reconnect — the bug audited 2026-11-29) with a LocalSystem BROKER that always runs one
  capture worker in whatever session the user is actually using.

    - Registers "WorkCapture Broker"          : WorkCapture.exe --broker, as SYSTEM, at startup.
    - Registers "WorkCapture Broker Watchdog"  : re-runs the broker task every 5 min if it died.
    - REMOVES the old "WorkCapture AutoStart" / "WorkCapture Watchdog" tasks and the HKCU Run entry,
      so no user-launched instance can run alongside the broker's worker and double-bill (Rule 22).

  Must run elevated (SYSTEM scheduled tasks + HKLM). Run once per VM at upgrade.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\WorkCapture'
)

$ErrorActionPreference = 'Stop'
$Exe = Join-Path $InstallDir 'WorkCapture.exe'
if (-not (Test-Path $Exe)) { throw "WorkCapture.exe not found at $Exe. Deploy the 1.10.0 build there first." }

function Assert-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p  = New-Object Security.Principal.WindowsPrincipal($id)
    if (-not $p.IsInRole([Security.Principal.WindowsBuiltinRole]::Administrator)) {
        throw "Run this elevated (Administrator)."
    }
}
Assert-Admin

Write-Host "== Removing old per-user auto-start (prevents a rogue second worker) ==" -ForegroundColor Cyan
foreach ($tn in @('WorkCapture AutoStart','WorkCapture Watchdog')) {
    schtasks.exe /Delete /TN $tn /F 2>$null | Out-Null
    Write-Host "  removed task: $tn" -ForegroundColor Gray
}
# HKCU Run entry (installer added it under the current user). Remove for every loaded user hive.
try {
    Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'WorkCapture' -ErrorAction SilentlyContinue
    Write-Host "  removed HKCU Run value: WorkCapture" -ForegroundColor Gray
} catch { }

Write-Host "== Registering the broker (SYSTEM) ==" -ForegroundColor Cyan
$BrokerTN   = 'WorkCapture Broker'
$WatchdogTN = 'WorkCapture Broker Watchdog'
$brokerTr   = "`"$Exe`" --broker"

# Broker: run at startup as SYSTEM, highest privileges (needs SeTcbPrivilege for CreateProcessAsUser).
schtasks.exe /Create /TN $BrokerTN /TR $brokerTr /SC ONSTART /RU SYSTEM /RL HIGHEST /F | Out-Null
Write-Host "  registered '$BrokerTN' (SYSTEM, at startup)." -ForegroundColor Green

# Watchdog: every 5 min, (re)run the broker task. MultipleInstances defaults to IgnoreNew, so this
# is a no-op while the broker is alive and restarts it if it died. Belt-and-suspenders.
$watchTr = "schtasks.exe /Run /TN `"$BrokerTN`""
schtasks.exe /Create /TN $WatchdogTN /TR $watchTr /SC MINUTE /MO 5 /RU SYSTEM /RL HIGHEST /F | Out-Null
Write-Host "  registered '$WatchdogTN' (every 5 min)." -ForegroundColor Green

Write-Host "== Starting now ==" -ForegroundColor Cyan
# Stop any user-session worker/broker left running, then start the broker; it will spawn the worker
# into the active session within one poll (~5s).
Get-Process WorkCapture -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1
schtasks.exe /Run /TN $BrokerTN | Out-Null
Write-Host "  broker started. A worker should appear in your session within ~5s." -ForegroundColor Green

Write-Host ""
Write-Host "Done. WorkCapture 1.10.0 active-session mode installed." -ForegroundColor Cyan
Write-Host "Verify:  Get-Process WorkCapture   (expect two: the SYSTEM broker + your session worker)" -ForegroundColor Gray
Write-Host "Logs:    $InstallDir\logs\broker.log   and the usual worker log" -ForegroundColor Gray
