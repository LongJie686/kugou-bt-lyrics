# Builds the hidden launcher and registers the logon task. -Uninstall removes the task.
param([switch]$Uninstall, [switch]$NoStart)
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$TaskName = 'KugouBtLyrics'
$User = (whoami).Trim()

if ($Uninstall) {
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
        'task removed'
    } else { 'task not found' }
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
if (-not $NoStart) { Start-ScheduledTask -TaskName $TaskName; 'task started' }
