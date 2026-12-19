# AvctpWatchdog: restarts the Bluetooth AVCTP service (BthAvctpSvc) when it hangs.
# A hung AVCTP service stops forwarding the media session title to the speaker over AVRCP,
# while everything on the PC side (session, title, service state) still looks healthy.
# Seen once: its host process had piled up 463 threads (normal is about 20), and a restart sat
# in Stop Pending until that process was ended. Fast startup carries such a hang across shutdowns.
# install.ps1 copies this script to Program Files and runs it as SYSTEM at logon and every 5 minutes.
param(
    [int]$MaxThreads = 100,
    [int]$StopWaitSec = 10,
    [int]$CooldownMin = 30,
    [string]$LogDir = ''
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'BthAvctpSvc'
if (-not $LogDir) { $LogDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
$LogFile = Join-Path $LogDir 'avctp-watchdog.log'
$StateFile = Join-Path $LogDir 'avctp-watchdog.last'
$Utf8NoBom = New-Object Text.UTF8Encoding $false

function Write-Log([string]$Message) {
    try {
        $fi = New-Object IO.FileInfo $LogFile
        if ($fi.Exists -and $fi.Length -gt 1MB) { Move-Item -LiteralPath $LogFile -Destination ($LogFile + '.1') -Force }
        [IO.File]::AppendAllText($LogFile, (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $Message + "`r`n", $Utf8NoBom)
    } catch { }
}

function Get-AvctpState {
    $svc = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
    if (-not $svc) { return $null }
    $threads = -1
    if ($svc.ProcessId -gt 0) {
        $p = Get-Process -Id $svc.ProcessId -ErrorAction SilentlyContinue
        if ($p) { $threads = $p.Threads.Count }
    }
    return [pscustomobject]@{ State = [string]$svc.State; ProcessId = [int]$svc.ProcessId; Threads = $threads }
}

function Wait-Stopped([int]$Seconds) {
    for ($i = 0; $i -lt $Seconds * 2; $i++) {
        if ((Get-AvctpState).State -eq 'Stopped') { return $true }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Test-Cooldown {
    if (-not (Test-Path -LiteralPath $StateFile)) { return $false }
    $ticks = 0L
    if (-not [long]::TryParse((Get-Content -LiteralPath $StateFile -Raw).Trim(), [ref]$ticks)) { return $false }
    return ((Get-Date) - (New-Object DateTime $ticks)).TotalMinutes -lt $CooldownMin
}

function Restart-Avctp($State) {
    [IO.File]::WriteAllText($StateFile, [string](Get-Date).Ticks)
    if ($State.State -eq 'Running') { & sc.exe stop $ServiceName | Out-Null }
    if (-not (Wait-Stopped $StopWaitSec)) {
        $cur = Get-AvctpState
        if ($cur.ProcessId -le 0) { Write-Log ('no host process while ' + $cur.State); return }
        # Ending the host only takes this service down when it runs alone in its svchost.
        $hosted = @(Get-CimInstance Win32_Service -Filter ('ProcessId=' + $cur.ProcessId) | ForEach-Object { $_.Name })
        if ($hosted.Count -ne 1 -or $hosted[0] -ne $ServiceName) {
            Write-Log ('host process ' + $cur.ProcessId + ' also runs ' + ($hosted -join ',') + ', left alone')
            return
        }
        Stop-Process -Id $cur.ProcessId -Force
        Write-Log ('ended host process ' + $cur.ProcessId)
        if (-not (Wait-Stopped $StopWaitSec)) { Write-Log 'service still not stopped'; return }
    }
    Start-Service -Name $ServiceName
    Start-Sleep -Seconds 3
    $n = Get-AvctpState
    Write-Log ('restarted: state=' + $n.State + ' pid=' + $n.ProcessId + ' threads=' + $n.Threads)
}

try {
    $s = Get-AvctpState
    if (-not $s -or $s.State -eq 'Stopped') { return }
    $reason = $null
    if ($s.Threads -gt $MaxThreads) {
        $reason = 'threads=' + $s.Threads
    } elseif ($s.State -eq 'Stop Pending' -or $s.State -eq 'Start Pending') {
        # A state change normally completes within a second; still pending after the wait means stuck.
        Start-Sleep -Seconds $StopWaitSec
        $s = Get-AvctpState
        if ($s -and ($s.State -eq 'Stop Pending' -or $s.State -eq 'Start Pending')) { $reason = 'stuck in ' + $s.State }
    }
    if (-not $reason) { return }
    if (Test-Cooldown) { Write-Log ('hung (' + $reason + ') again within ' + $CooldownMin + ' min of the last restart, skipped'); return }
    Write-Log ('hung (' + $reason + ', state=' + $s.State + ', pid=' + $s.ProcessId + '), restarting')
    Restart-Avctp $s
} catch {
    Write-Log ('error: ' + $_.Exception.Message)
    exit 1
}
