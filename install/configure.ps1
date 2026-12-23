# Configures an installed AudioSwitch. Used by the installer and by setup.ps1 (source builds).
# Layout under -InstallDir: AudioSwitch.exe, NAudio.dll, sender\AudioOverIP-headless.exe, local\.
# The two machines find each other on the LAN by themselves (signed UDP discovery), so no address is needed.
#
#   configure.ps1 [-Hotkey F13] [-PairingCode X] [-Firewall]   write config, register logon tasks, start both
#   configure.ps1 -PeerHost 192.0.2.20 ...                      optional fixed peer, only used when discovery can't see it
#   configure.ps1 -Stop                                         stop both cleanly and remove the tasks (before an upgrade)
#   configure.ps1 -Uninstall                                    -Stop, plus remove the firewall rules
param(
    [string]$InstallDir = $PSScriptRoot,
    [string]$PeerHost,
    [int]$Port = 8080,
    [int]$ControlPort = 8091,
    [int]$DiscoveryPort = 8092,
    # Push hotkey for this machine, e.g. F13 or Ctrl+Alt+F9. Shift plus it becomes pull.
    [string]$Hotkey,
    # Shared secret for audio encryption and signed control messages. Leave out on the first machine to
    # generate one, then pass the same code on the other machine.
    [string]$PairingCode,
    [switch]$Firewall,
    [switch]$Stop,
    [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'
$senderTask = 'Audio Over IP sender (headless)'
$switchTask = 'AudioSwitch'
$switchExe = Join-Path $InstallDir 'AudioSwitch.exe'
$senderExe = Join-Path $InstallDir 'sender\AudioOverIP-headless.exe'
$log = Join-Path $InstallDir 'install.log'

function Say($msg) {
    $msg
    try { Add-Content $log ("{0:s} {1}" -f (Get-Date), $msg) } catch { }
}

function Invoke-Elevated($command) {
    Start-Process powershell -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList '-NoProfile', '-Command', $command
}

function Stop-AudioSwitch {
    foreach ($t in $switchTask, $senderTask) {
        if (Get-ScheduledTask -TaskName $t -ErrorAction SilentlyContinue) {
            Unregister-ScheduledTask -TaskName $t -Confirm:$false
            Say "Removed scheduled task '$t'"
        }
    }
    # Ask AudioSwitch to quit so it unmutes whatever it muted, then make sure.
    $running = Get-Process AudioSwitch -ErrorAction SilentlyContinue
    if ($running) {
        $exe = $running[0].Path
        if ($exe -and (Test-Path $exe)) { Start-Process $exe -ArgumentList '--quit' -Wait }
        for ($i = 0; $i -lt 20 -and (Get-Process AudioSwitch -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
        Get-Process AudioSwitch -ErrorAction SilentlyContinue | Stop-Process -Force
        Say 'Stopped AudioSwitch'
    }
    if (Get-Process AudioOverIP-headless -ErrorAction SilentlyContinue) {
        Get-Process AudioOverIP-headless | Stop-Process -Force
        Say 'Stopped the headless sender'
    }
}

function Register-LogonTask($name, $exe, $arguments) {
    $action = if ($arguments) { New-ScheduledTaskAction -Execute $exe -Argument $arguments -WorkingDirectory (Split-Path $exe) }
              else { New-ScheduledTaskAction -Execute $exe -WorkingDirectory (Split-Path $exe) }
    $user = "$env:USERDOMAIN\$env:USERNAME"
    $logon = New-ScheduledTaskTrigger -AtLogOn -User $user
    # Task Scheduler's restart-on-failure only covers a failed launch, not a crash or a non-zero exit.
    # A once-a-minute repeat with IgnoreNew restarts the program within a minute and is a no-op while it runs.
    $watchdog = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)
    # Priority 3 is above normal. The default (7) is for background work: below-normal CPU, low disk and low
    # memory priority, so a busy PC can stall the audio programs long enough to drop frames.
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 `
        -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew `
        -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
        -Priority 3
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
    Register-ScheduledTask -TaskName $name -Action $action -Trigger @($logon, $watchdog) -Settings $settings -Principal $principal -Force | Out-Null
    Start-ScheduledTask -TaskName $name
    Say "Registered and started scheduled task '$name'"
}

if ($Stop -or $Uninstall) {
    Stop-AudioSwitch
    if ($Uninstall -and (Get-NetFirewallRule -DisplayName 'AudioSwitch sender', 'AudioSwitch control', 'AudioSwitch discovery' -ErrorAction SilentlyContinue)) {
        try {
            Invoke-Elevated "Remove-NetFirewallRule -DisplayName 'AudioSwitch sender','AudioSwitch control','AudioSwitch discovery' -ErrorAction SilentlyContinue"
            Say 'Removed firewall rules'
        }
        catch { Say "Firewall rules left in place (admin declined): $($_.Exception.Message)" }
    }
    exit 0
}

if (-not (Test-Path $switchExe) -or -not (Test-Path $senderExe)) { throw "AudioSwitch isn't installed in $InstallDir" }

# ---- config ----
$localDir = Join-Path $InstallDir 'local'
$config = Join-Path $localDir 'network.json'
$cache = Join-Path $localDir 'peer-cache.txt'
New-Item -ItemType Directory -Force $localDir | Out-Null
$net = [ordered]@{ senderPort = $Port; controlPort = $ControlPort; discoveryPort = $DiscoveryPort }
if (Test-Path $config) {
    $old = Get-Content $config -Raw | ConvertFrom-Json
    # Upgrade from 1.0/1.1: the fixed peer address becomes the "last seen" fallback; discovery takes over.
    if ($old.peer -and $old.peer.host -and -not $PeerHost -and -not (Test-Path $cache)) {
        $oldControl = if ($old.peer.controlPort) { $old.peer.controlPort } else { $ControlPort }
        $oldPort = if ($old.peer.port) { $old.peer.port } else { $Port }
        Set-Content $cache "$($old.peer.host)|$oldPort|$oldControl" -Encoding ASCII
        Say "Moved the old fixed peer address $($old.peer.host) to the fallback cache; discovery finds the peer from now on"
    }
}
if ($PeerHost) {
    $net.peer = [ordered]@{ host = $PeerHost; port = $Port; controlPort = $ControlPort }
    Say "Fixed fallback peer: $PeerHost"
}
$net | ConvertTo-Json | Set-Content $config -Encoding ASCII
# ---- pairing code ----
$keyFile = Join-Path $localDir 'key.txt'
$prefsFile = Join-Path $InstallDir 'prefs.txt'
function Get-NormalizedCode($s) { (($s.ToUpperInvariant().ToCharArray() | Where-Object { $_ -match '[A-Z2-7]' }) -join '') }
if ($PairingCode) {
    $code = Get-NormalizedCode $PairingCode
    if ($code.Length -lt 16) { throw 'That pairing code is too short. Copy it exactly from the other machine (tray > Preferences > Show pairing code).' }
    Set-Content $keyFile $code -Encoding ASCII
    Say 'Pairing code: set from the one entered'
}
elseif (-not (Test-Path $keyFile)) {
    $bytes = New-Object byte[] 20
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'
    $bits = ($bytes | ForEach-Object { [Convert]::ToString($_, 2).PadLeft(8, '0') }) -join ''
    $code = -join (0..($bits.Length / 5 - 1) | ForEach-Object { $alphabet[[Convert]::ToInt32($bits.Substring($_ * 5, 5), 2)] })
    Set-Content $keyFile $code -Encoding ASCII
    Say 'Pairing code: generated a new one (tray > Preferences > Show pairing code)'
}
# Only this user may read the key.
& icacls $keyFile /inheritance:r /grant:r "$($env:USERNAME):(F)" | Out-Null

if ($Hotkey) {
    Add-Type -AssemblyName System.Windows.Forms
    $mod = 0; $key = $null
    foreach ($part in $Hotkey.Split('+') | ForEach-Object { $_.Trim() }) {
        switch -Regex ($part) {
            '^(ctrl|control)$' { $mod = $mod -bor 2 }
            '^alt$'            { $mod = $mod -bor 1 }
            '^shift$'          { $mod = $mod -bor 4 }
            '^win$'            { $mod = $mod -bor 8 }
            default            { $key = $part }
        }
    }
    $vk = [int][System.Windows.Forms.Keys]::Parse([System.Windows.Forms.Keys], $key, $true)
    Set-Content (Join-Path $InstallDir 'hotkey.txt') "$mod,$vk" -Encoding ASCII
    Say "Hotkey: $Hotkey"
}

# ---- playback device check ----
$render = @(Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue |
    Where-Object { $_.InstanceId -like 'SWD\MMDEVAPI\{0.0.0.00000000}*' })
if ($render.Count -eq 0) { Say 'WARNING: no active playback device. The sender has nothing to capture until one is connected or enabled.' }

# ---- firewall: AudioSwitch's ports, from the local subnet ----
# The peer's address can change, so the rules allow the local subnet. Audio is encrypted and every control
# message and discovery beacon is signed with the pairing code.
function Test-FirewallRules {
    $want = @{
        'AudioSwitch sender'    = @('TCP', "$Port")
        'AudioSwitch control'   = @('TCP', "$ControlPort")
        'AudioSwitch discovery' = @('UDP', "$DiscoveryPort")
    }
    foreach ($name in $want.Keys) {
        $r = @(Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue)
        if ($r.Count -ne 1 -or "$($r[0].Enabled)" -ne 'True' -or "$($r[0].Action)" -ne 'Allow') { return $false }
        $pf = $r[0] | Get-NetFirewallPortFilter
        $af = $r[0] | Get-NetFirewallAddressFilter
        if ("$($pf.Protocol)" -ne $want[$name][0] -or "$($pf.LocalPort)" -ne $want[$name][1] -or ($af.RemoteAddress -join ',') -ne 'LocalSubnet') { return $false }
    }
    return $true
}
if ($Firewall -and (Test-FirewallRules)) {
    Say 'Firewall: rules already in place'
}
elseif ($Firewall) {
    $cmd = "Remove-NetFirewallRule -DisplayName 'AudioSwitch sender','AudioSwitch control','AudioSwitch discovery' -ErrorAction SilentlyContinue; " +
           "New-NetFirewallRule -DisplayName 'AudioSwitch sender' -Direction Inbound -Protocol TCP -LocalPort $Port -RemoteAddress LocalSubnet -Action Allow | Out-Null; " +
           "New-NetFirewallRule -DisplayName 'AudioSwitch control' -Direction Inbound -Protocol TCP -LocalPort $ControlPort -RemoteAddress LocalSubnet -Action Allow | Out-Null; " +
           "New-NetFirewallRule -DisplayName 'AudioSwitch discovery' -Direction Inbound -Protocol UDP -LocalPort $DiscoveryPort -RemoteAddress LocalSubnet -Action Allow | Out-Null"
    try { Invoke-Elevated $cmd; Say "Firewall: allowed TCP $Port, TCP $ControlPort and UDP $DiscoveryPort inbound from the local subnet" }
    catch { Say "WARNING: firewall rules not added (admin declined). Command: $cmd" }
}
Stop-AudioSwitch
Register-LogonTask $senderTask $senderExe "-port $Port -keyfile `"$keyFile`" -prefsfile `"$prefsFile`""
Register-LogonTask $switchTask $switchExe $null

# Windows 11 hides new tray icons under "^". Pin AudioSwitch's once Windows has registered it.
for ($i = 0; $i -lt 20; $i++) {
    $entry = Get-ChildItem 'HKCU:\Control Panel\NotifyIconSettings' -ErrorAction SilentlyContinue |
        Where-Object { (Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).ExecutablePath -ieq $switchExe } | Select-Object -First 1
    if ($entry) {
        Set-ItemProperty $entry.PSPath -Name IsPromoted -Value 1 -Type DWord
        Say 'Tray icon pinned to the taskbar'
        break
    }
    Start-Sleep -Milliseconds 500
}
Say "Configured. AudioSwitch state: $InstallDir\state.txt"
