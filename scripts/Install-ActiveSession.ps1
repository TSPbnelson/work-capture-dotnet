<#
.SYNOPSIS
  Install WorkCapture in active-session (trigger) mode. v1.10.2+.

.DESCRIPTION
  Replaces the old per-user auto-start (which pinned one agent to a single session and went blind on
  RDP reconnect -- the bug audited 2026-11-29) with a scheduled task that Windows itself launches in
  the interactive session at logon AND on every RDP reconnect. No SYSTEM broker: the short-lived
  SYSTEM-broker design was dropped 2026-11-30 because its CreateProcessAsUser launch built a
  subtly-wrong session token and the worker died before Main. Task Scheduler builds the correct
  token, so the worker starts reliably in the session the user is actually using.

    - Registers ONE task "WorkCapture Worker": runs WorkCapture.exe --worker as the interactive user,
      Highest privileges, triggered At Logon + on TS session Logon (21) and Reconnect (25).
    - MultipleInstances = Parallel, so a NEW session (reconnect into a fresh session) always gets its
      own worker. The worker's single-instance guard is session-scoped (Local\ mutex), so there is
      never more than one worker per session (Rule 22: exactly one, no double capture).
    - The worker self-exits ~30s after its session goes Disconnected, so a dead session stops billing.
    - REMOVES the old "WorkCapture AutoStart" / "WorkCapture Watchdog" / "WorkCapture Broker" tasks and
      the HKCU Run entry, so nothing else launches a second, blind agent.

  Uses Register-ScheduledTask (not schtasks.exe) so arguments and triggers pass cleanly.
  Must run elevated, while the target user is logged on (so the interactive user can be detected).
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\WorkCapture',
    # Override the interactive user if auto-detection is wrong (e.g. 'AzureAD\BradNelson', 'DOMAIN\user').
    [string]$User = ''
)

$ErrorActionPreference = 'Stop'
$Exe = Join-Path $InstallDir 'WorkCapture.exe'
if (-not (Test-Path $Exe)) { throw "WorkCapture.exe not found at $Exe. Copy the 1.10.2 build there first." }

$id = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltinRole]::Administrator)) {
    throw "Run this elevated (Administrator)."
}

# --- detect the interactive user (the account the agent must run as) ---
# Win32_ComputerSystem.UserName reports only a CONSOLE session, so it is blank for an RDP/ScreenConnect
# session. Fall back to the owner of explorer.exe, which is the interactive user in any session type.
if (-not $User) { $User = (Get-CimInstance Win32_ComputerSystem).UserName }
if (-not $User) {
    $User = Get-Process explorer -IncludeUserName -ErrorAction SilentlyContinue |
            Select-Object -First 1 -ExpandProperty UserName
}
if (-not $User) {
    throw "No interactive user is logged on, so the worker's run-as account can't be determined. " +
          "Log the target user in and re-run, or pass -User 'DOMAIN\user'."
}
Write-Host "Interactive user: $User" -ForegroundColor Cyan

$WorkerTN = 'WorkCapture Worker'

Write-Host "== Removing old launchers (prevent a second, blind agent) ==" -ForegroundColor Cyan
foreach ($tn in @('WorkCapture AutoStart','WorkCapture Watchdog','WorkCapture Broker','WorkCapture Broker Watchdog')) {
    Unregister-ScheduledTask -TaskName $tn -Confirm:$false -ErrorAction SilentlyContinue
    Write-Host "  removed task if present: $tn" -ForegroundColor Gray
}
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'WorkCapture' -ErrorAction SilentlyContinue
Write-Host "  removed HKCU Run value: WorkCapture (if present)" -ForegroundColor Gray

Write-Host "== Registering the Worker task (interactive, follows logon + reconnect) ==" -ForegroundColor Cyan
$action = New-ScheduledTaskAction -Execute $Exe -Argument '--worker' -WorkingDirectory $InstallDir
$principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Highest

# Triggers: at logon for this user, plus TS session-manager Logon (21) and Reconnect (25) events.
$tLogon = New-ScheduledTaskTrigger -AtLogOn -User $User
$cls = Get-CimClass -Namespace Root/Microsoft/Windows/TaskScheduler -ClassName MSFT_TaskEventTrigger
function New-TsEventTrigger([int]$eventId) {
    $t = New-CimInstance -CimClass $cls -ClientOnly
    $t.Enabled = $true
    $t.Subscription = "<QueryList><Query Id='0' Path='Microsoft-Windows-TerminalServices-LocalSessionManager/Operational'><Select Path='Microsoft-Windows-TerminalServices-LocalSessionManager/Operational'>*[System[(EventID=$eventId)]]</Select></Query></QueryList>"
    return $t
}
$tConnect   = New-TsEventTrigger 21   # session logon
$tReconnect = New-TsEventTrigger 25   # session reconnect

$settings = New-ScheduledTaskSettingsSet -MultipleInstances Parallel -StartWhenAvailable `
                -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                -ExecutionTimeLimit ([TimeSpan]::Zero)

Register-ScheduledTask -TaskName $WorkerTN -Action $action -Principal $principal `
    -Trigger @($tLogon, $tConnect, $tReconnect) -Settings $settings -Force | Out-Null
Write-Host "  registered '$WorkerTN' (run as $User, triggers: logon + reconnect)." -ForegroundColor Green

Write-Host "== Starting now ==" -ForegroundColor Cyan
Get-Process WorkCapture -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1
Start-ScheduledTask -TaskName $WorkerTN
Start-Sleep -Seconds 8

$procs = @(Get-Process WorkCapture -ErrorAction SilentlyContinue | Select-Object Id, SessionId)
if ($procs.Count -ge 1) {
    Write-Host "  OK: worker running." -ForegroundColor Green
    $procs | ForEach-Object { Write-Host ("    pid=$($_.Id) session=$($_.SessionId)") -ForegroundColor Gray }
} else {
    Write-Host "  NONE running - the worker didn't start. Check C:\WorkCapture\logs\worker-startup.log" -ForegroundColor Red
}

Write-Host ""
Write-Host "Done. Verify:  Get-Process WorkCapture | Select Id, SessionId" -ForegroundColor Gray
Write-Host "   expect one worker in the user's interactive session. Logs: $InstallDir\logs" -ForegroundColor Gray
