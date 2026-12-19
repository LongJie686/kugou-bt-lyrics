# Builds the hidden launcher and registers the logon task. -Uninstall removes the tasks.
# Run as administrator to also register the AVCTP watchdog (a SYSTEM task, see AvctpWatchdog.ps1).
param([switch]$Uninstall, [switch]$NoStart)
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$TaskName = 'KugouBtLyrics'
$User = (whoami).Trim()
$WatchdogTask = 'KugouBtLyrics-AvctpWatchdog'
# Program Files: only administrators can change a script that runs as SYSTEM.
$WatchdogDir = Join-Path $env:ProgramFiles 'KugouBtLyrics'
$IsAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

function Install-Watchdog {
    [void][IO.Directory]::CreateDirectory($WatchdogDir)
    $script = Join-Path $WatchdogDir 'AvctpWatchdog.ps1'
    if (Test-Path -LiteralPath $script) { Remove-Item -LiteralPath $script -Force }
    Copy-Item -LiteralPath (Join-Path $Root 'AvctpWatchdog.ps1') -Destination $script
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -WorkingDirectory $WatchdogDir `
        -Argument ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $script + '"')
    $triggers = @(
        (New-ScheduledTaskTrigger -AtLogOn),
        (New-ScheduledTaskTrigger -Once -At (Get-Date).Date -RepetitionInterval (New-TimeSpan -Minutes 5))
    )
    $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
        -ExecutionTimeLimit (New-TimeSpan -Minutes 2) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $WatchdogTask -Action $action -Trigger $triggers -Principal $principal -Settings $settings `
        -Description 'Restart the Bluetooth AVCTP service (BthAvctpSvc) when it hangs' -Force | Out-Null
    'watchdog task registered: ' + $script
}

if ($Uninstall) {
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
        'task removed'
    } else { 'task not found' }
    if (Get-ScheduledTask -TaskName $WatchdogTask -ErrorAction SilentlyContinue) {
        if ($IsAdmin) {
            Unregister-ScheduledTask -TaskName $WatchdogTask -Confirm:$false
            if (Test-Path -LiteralPath $WatchdogDir) { Remove-Item -LiteralPath $WatchdogDir -Recurse -Force }
            'watchdog removed'
        } else { 'watchdog task left in place: run -Uninstall as administrator to remove it' }
    }
    return
}

$exe = Join-Path $Root 'KugouBtLyrics.exe'
if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 20 -and (Get-ScheduledTask -TaskName $TaskName).State -eq 'Running'; $i++) { Start-Sleep -Milliseconds 500 }
}
if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe -Force }
Add-Type -Path (Join-Path $Root 'Launcher.cs') -OutputAssembly $exe -OutputType WindowsApplication
'launcher built: ' + $exe

$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $Root
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $User
$principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -StartWhenAvailable
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
    -Description 'Show KuGou lyrics on the Bluetooth speaker (AVRCP title)' -Force | Out-Null
'task registered for ' + $User
if ($IsAdmin) { Install-Watchdog } else { 'watchdog skipped: run install.ps1 as administrator to register it' }
if (-not $NoStart) { Start-ScheduledTask -TaskName $TaskName; 'task started' }
