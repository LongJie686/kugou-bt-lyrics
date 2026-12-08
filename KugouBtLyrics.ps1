# KugouBtLyrics: publishes the current KuGou lyric line as the Windows media session title,
# which Windows forwards to the connected Bluetooth speaker over AVRCP.
# Dormant until the configured Bluetooth device is connected and KuGou is playing a song.
param([switch]$Console)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$LogDir = Join-Path $Root 'logs'
[void][IO.Directory]::CreateDirectory($LogDir)
$LogFile = Join-Path $LogDir 'bridge.log'
$Utf8NoBom = New-Object Text.UTF8Encoding $false

function Write-RawLog([string]$Line) {
    try {
        $fi = New-Object IO.FileInfo $LogFile
        if ($fi.Exists -and $fi.Length -gt 2MB) { Move-Item -LiteralPath $LogFile -Destination ($LogFile + '.1') -Force }
        [IO.File]::AppendAllText($LogFile, $Line + "`r`n", $Utf8NoBom)
    } catch { }
    if ($Console) { Write-Host $Line }
}
function Write-Log([string]$Message) { Write-RawLog ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') + ' ' + $Message) }
function Sync-NativeLog { $m = $null; while ([KgBt.Log]::Queue.TryDequeue([ref]$m)) { Write-RawLog $m } }

# ---- single instance ----
$mutex = New-Object Threading.Mutex($false, 'Local\KugouBtLyrics')
$owned = $false
try { $owned = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
if (-not $owned) { exit 0 }

# ---- config ----
$Cfg = [ordered]@{
    BluetoothAddress = ''                    # speaker MAC such as 'AA:BB:CC:DD:EE:FF'; empty = no Bluetooth requirement
    RequireBluetooth = $true
    LeadMs           = 0                     # positive shows lines earlier
    ShowTranslation  = $false                # append KuGou translation to the line
    PollMs           = 150
}
$cfgPath = Join-Path $Root 'config.json'
if (Test-Path -LiteralPath $cfgPath) {
    try {
        $j = [IO.File]::ReadAllText($cfgPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
        foreach ($k in @($Cfg.Keys)) { if ($null -ne $j.PSObject.Properties[$k]) { $Cfg[$k] = $j.$k } }
    } catch { Write-Log ('config.json ignored: ' + $_.Exception.Message) }
}

# ---- native helpers ----
Add-Type -Path (Join-Path $Root 'Native.cs'), (Join-Path $Root 'Engine.cs') -ReferencedAssemblies System.Web.Extensions

# ---- WinRT ----
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$AsTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
function Wait-WinRt($Operation, [Type]$ResultType) {
    $task = $AsTaskGeneric.MakeGenericMethod($ResultType).Invoke($null, @($Operation))
    if (-not $task.Wait(10000)) { throw 'WinRT call timed out' }
    $task.Result
}
[void][Windows.Devices.Bluetooth.BluetoothDevice, Windows.Devices.Bluetooth, ContentType = WindowsRuntime]
[void][Windows.Media.Playback.MediaPlayer, Windows.Media.Playback, ContentType = WindowsRuntime]
[void][Windows.Media.Core.MediaSource, Windows.Media.Core, ContentType = WindowsRuntime]
[void][Windows.Media.MediaPlaybackType, Windows.Media, ContentType = WindowsRuntime]
[void][Windows.Media.SystemMediaTransportControlsTimelineProperties, Windows.Media, ContentType = WindowsRuntime]

# WinRT event handlers (speaker buttons, Bluetooth connection changes) need a csc-built helper:
# PowerShell 5.1 cannot subscribe to WinRT events and Add-Type cannot reference .winmd files.
$script:WinRtReady = $false
function Initialize-WinRtHelper {
    $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $md = Join-Path $env:WINDIR 'System32\WinMetadata'
    $src = Join-Path $Root 'WinRt.cs'
    $dll = Join-Path $Root 'KgBtWinRt.dll'
    try {
        if (-not (Test-Path -LiteralPath $dll) -or (Get-Item -LiteralPath $dll).LastWriteTime -lt (Get-Item -LiteralPath $src).LastWriteTime) {
            $refs = @('System.Runtime.dll', 'System.Runtime.WindowsRuntime.dll', 'System.Runtime.InteropServices.WindowsRuntime.dll' | ForEach-Object { '/r:' + (Join-Path $fw $_) }) +
                @('Windows.Media.winmd', 'Windows.Foundation.winmd', 'Windows.Devices.winmd' | ForEach-Object { '/r:' + (Join-Path $md $_) })
            $out = & (Join-Path $fw 'csc.exe') /nologo /target:library ('/out:' + $dll) $refs $src 2>&1
            if ($LASTEXITCODE -ne 0) { throw ('csc failed: ' + (($out | Out-String).Trim())) }
        }
        [void][Reflection.Assembly]::LoadFrom($dll)
        $script:WinRtReady = $true
    } catch { Write-Log ('WinRT helper unavailable (no speaker buttons): ' + $_.Exception.Message) }
}
Initialize-WinRtHelper

# ---- bluetooth ----
$BtAddress = [uint64]0
$hex = ([string]$Cfg.BluetoothAddress) -replace '[^0-9A-Fa-f]', ''
if ($Cfg.RequireBluetooth -and $hex.Length -eq 12) { $BtAddress = [Convert]::ToUInt64($hex, 16) }
$script:BtDev = $null; $script:BtNextResolve = [datetime]::MinValue
function Test-Bluetooth {
    if ($BtAddress -eq 0) { return $true }
    if ($null -eq $script:BtDev) {
        if ((Get-Date) -lt $script:BtNextResolve) { return $false }
        $script:BtNextResolve = (Get-Date).AddSeconds(30)
        $dev = $null
        try { $dev = Wait-WinRt ([Windows.Devices.Bluetooth.BluetoothDevice]::FromBluetoothAddressAsync($BtAddress)) ([Windows.Devices.Bluetooth.BluetoothDevice]) }
        catch { Write-Log ('bluetooth lookup failed, retry in 30s: ' + $_.Exception.Message); return $false }
        if ($null -eq $dev) { Write-Log 'bluetooth device not found (not paired?), retry in 30s'; return $false }
        $script:BtDev = $dev
        Write-Log ('bluetooth device: ' + $dev.Name)
        if ($script:WinRtReady) { try { [KgBt.BtWatch]::Attach($dev) } catch { Write-Log ('bluetooth watch failed: ' + $_.Exception.Message) } }
    }
    try {
        if ($script:WinRtReady -and [KgBt.BtWatch]::State -ge 0) { return ([KgBt.BtWatch]::State -eq 1) }
        return ($script:BtDev.ConnectionStatus -eq [Windows.Devices.Bluetooth.BluetoothConnectionStatus]::Connected)
    } catch {
        Write-Log ('bluetooth status failed: ' + $_.Exception.Message)
        $script:BtDev = $null
        return $false
    }
}

# ---- KuGou lyric folder ----
function Get-LyricDir {
    $ini = Join-Path $env:APPDATA 'KuGou8\KuGou.ini'
    if (-not (Test-Path -LiteralPath $ini)) { return $null }
    $m = Select-String -LiteralPath $ini -Pattern '^DownloadPath=(.+)$' | Select-Object -First 1
    if ($null -eq $m) { return $null }
    $dir = Join-Path $m.Matches[0].Groups[1].Value.Trim() 'Lyric'
    if (Test-Path -LiteralPath $dir) { return $dir }
    return $null
}

# ---- media session ----
$script:Mp = $null; $script:Smtc = $null; $script:Du = $null
$script:Shown = ''; $script:MpPlaying = $null; $script:NextTimeline = [datetime]::MinValue
$script:IgnoreButtonsUntil = [datetime]::MinValue

function Get-SilenceWav {
    $wav = Join-Path $Root 'silence.wav'
    if (Test-Path -LiteralPath $wav) { return $wav }
    $rate = 44100; $bytes = $rate * 4 * 2
    $tmp = $wav + '.tmp'
    $fs = [IO.File]::Create($tmp)
    try {
        $bw = New-Object IO.BinaryWriter($fs); $a = [Text.Encoding]::ASCII
        $bw.Write($a.GetBytes('RIFF')); $bw.Write([int](36 + $bytes)); $bw.Write($a.GetBytes('WAVEfmt '))
        $bw.Write([int]16); $bw.Write([int16]1); $bw.Write([int16]2); $bw.Write([int]$rate); $bw.Write([int]($rate * 4))
        $bw.Write([int16]4); $bw.Write([int16]16); $bw.Write($a.GetBytes('data')); $bw.Write([int]$bytes)
        $bw.Write((New-Object byte[] $bytes)); $bw.Flush()
    } finally { $fs.Dispose() }
    Move-Item -LiteralPath $tmp -Destination $wav -Force  # never leave a truncated wav behind
    return $wav
}

function Open-Session {
    $mp = New-Object Windows.Media.Playback.MediaPlayer
    try {
        $mp.CommandManager.IsEnabled = $false
        $mp.IsLoopingEnabled = $true
        $mp.Source = [Windows.Media.Core.MediaSource]::CreateFromUri([Uri](Get-SilenceWav))
        $smtc = $mp.SystemMediaTransportControls
        $smtc.IsEnabled = $true
        $smtc.IsPlayEnabled = $true; $smtc.IsPauseEnabled = $true
        $smtc.IsNextEnabled = $true; $smtc.IsPreviousEnabled = $true
        $du = $smtc.DisplayUpdater
        $du.Type = [Windows.Media.MediaPlaybackType]::Music
    } catch { try { $mp.Dispose() } catch { }; throw }
    if ($script:WinRtReady) {
        try { [KgBt.SmtcButtons]::Hook($smtc) } catch { Write-Log ('button hook failed: ' + $_.Exception.Message) }
    }
    $script:Mp = $mp; $script:Smtc = $smtc; $script:Du = $du
    $script:Shown = ''; $script:MpPlaying = $null
    Write-Log 'media session opened'
}

function Close-Session {
    if ($null -eq $script:Mp) { return }
    try { $script:Mp.Pause() } catch { }
    try { $script:Mp.Dispose() } catch { }
    $script:Mp = $null; $script:Smtc = $null; $script:Du = $null
    Write-Log 'media session closed'
}

function Set-Display([string]$Title, [string]$Artist, [string]$Album) {
    $key = $Title + "`n" + $Artist + "`n" + $Album
    if ($key -eq $script:Shown) { return }
    $script:Du.MusicProperties.Title = $Title
    $script:Du.MusicProperties.Artist = $Artist
    $script:Du.MusicProperties.AlbumTitle = $Album
    $script:Du.Update()
    $script:Shown = $key
}

function Set-Playing([bool]$Playing) {
    if ($script:MpPlaying -eq $Playing) { return }
    if ($Playing) { $script:Mp.Play(); $script:Smtc.PlaybackStatus = [Windows.Media.MediaPlaybackStatus]::Playing }
    else { $script:Mp.Pause(); $script:Smtc.PlaybackStatus = [Windows.Media.MediaPlaybackStatus]::Paused }
    $script:MpPlaying = $Playing
}

function Update-Timeline($Snap) {
    if ((Get-Date) -lt $script:NextTimeline -or -not $Snap.PosValid -or $Snap.DurationSec -le 0) { return }
    $script:NextTimeline = (Get-Date).AddSeconds(1)
    $tl = New-Object Windows.Media.SystemMediaTransportControlsTimelineProperties
    $end = [TimeSpan]::FromSeconds([Math]::Max($Snap.DurationSec, $Snap.Pos))
    $tl.StartTime = [TimeSpan]::Zero; $tl.MinSeekTime = [TimeSpan]::Zero
    $tl.EndTime = $end; $tl.MaxSeekTime = $end
    $tl.Position = [TimeSpan]::FromSeconds($Snap.Pos)
    $script:Smtc.UpdateTimelineProperties($tl)
}

# Buttons pressed on the speaker land on this session; hand them to KuGou as media keys.
function Invoke-Buttons($Snap) {
    if (-not $script:WinRtReady) { return }
    $b = $null
    while ([KgBt.SmtcButtons]::Queue.TryDequeue([ref]$b)) {
        if ((Get-Date) -lt $script:IgnoreButtonsUntil) { Write-Log ('button ' + $b + ' ignored (echo guard)'); continue }
        $vk = 0
        switch ($b) {
            'Play' { if (-not $Snap.Playing) { $vk = 0xB3 } }
            'Pause' { if ($Snap.Playing) { $vk = 0xB3 } }
            'Stop' { if ($Snap.Playing) { $vk = 0xB3 } }
            'Next' { $vk = 0xB0 }
            'Previous' { $vk = 0xB1 }
        }
        if ($vk -ne 0) {
            [KgBt.Win]::TapMediaKey([byte]$vk)
            $script:IgnoreButtonsUntil = (Get-Date).AddSeconds(1.5)
        }
        Write-Log ('button ' + $b + ' -> ' + $(if ($vk) { 'media key 0x{0:X2}' -f $vk } else { 'no-op' }))
    }
}

function Get-DisplayLine($Snap) {
    if ($Snap.Line) {
        if ($Cfg.ShowTranslation -and $Snap.Trans) { return $Snap.Line + ' / ' + $Snap.Trans }
        return $Snap.Line
    }
    return $Snap.Song + ' - ' + $Snap.Artist
}

# ---- main loop ----
Write-Log ('start pid=' + $PID + ' bt=' + $Cfg.BluetoothAddress + ' require=' + $Cfg.RequireBluetooth + ' lead=' + $Cfg.LeadMs)
$engine = [KgBt.Engine]::new((Get-LyricDir), (Join-Path $Root 'cache'), [int]$Cfg.LeadMs)
$nextBt = [datetime]::MinValue; $btOk = $false; $lastState = ''; $errors = 0; $inactiveSince = $null
while ($true) {
    $active = $false
    try {
        $now = Get-Date
        if ($now -ge $nextBt) {
            $was = $btOk; $btOk = Test-Bluetooth; $nextBt = $now.AddSeconds(1)
            if ($btOk -and -not $was) { $engine.LyricDir = Get-LyricDir }
        }
        $snap = $null
        if ($btOk) { $snap = $engine.Step(); Sync-NativeLog }
        $active = $btOk -and $null -ne $snap -and $snap.KugouRunning -and $snap.HasSong
        $state = 'bt=' + $btOk + ' kugou=' + ($null -ne $snap -and $snap.KugouRunning) + ' active=' + $active
        if ($state -ne $lastState) { Write-Log $state; $lastState = $state }
        if ($active) {
            $inactiveSince = $null
            if ($null -eq $script:Mp) { Open-Session }
            Invoke-Buttons $snap
            Set-Display (Get-DisplayLine $snap) $snap.Artist $snap.Song
            Set-Playing $snap.Playing
            Update-Timeline $snap
        } elseif ($null -ne $script:Mp) {
            # KuGou drops the song from its title for about a second between tracks; keep the session through that gap.
            if (-not $btOk) { Close-Session; $inactiveSince = $null }
            elseif ($null -eq $inactiveSince) { $inactiveSince = $now }
            elseif (($now - $inactiveSince).TotalSeconds -ge 8) { Close-Session; $inactiveSince = $null }
        }
        $errors = 0
    } catch {
        $errors++
        Write-Log ('loop error #' + $errors + ': ' + $_.Exception.Message + ' @ line ' + $_.InvocationInfo.ScriptLineNumber)
        try { Close-Session } catch { }
        if ($errors -ge 20) { Write-Log 'too many consecutive errors, exiting for restart'; exit 1 }
        Start-Sleep -Seconds 2
    }
    if ($active -or $null -ne $script:Mp) { Start-Sleep -Milliseconds ([int]$Cfg.PollMs) } else { Start-Sleep -Milliseconds 1000 }
}
