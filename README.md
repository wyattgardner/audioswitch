# AudioSwitch

Send audio between two Windows machines on the same LAN, in either direction, with one hotkey. For example, a personal PC and a work laptop, each with its own speakers: press F13 on either one to play its audio through the other's speakers instead.

Each machine runs the same two pieces:

- a headless build of [Audio Over IP](https://github.com/ElTheLedge/Audio-Over-IP) that shares the machine's system audio over the LAN. It uses WASAPI loopback, so no driver is needed, which matters on locked-down work machines.
- AudioSwitch, a tray app that plays the other machine's audio, handles the hotkeys, and coordinates with the other AudioSwitch.

Both start on their own at sign-in. The two machines find each other on the LAN by themselves. There's no IP address to enter, and nothing breaks when an address changes. All they share is a pairing code.

## Switching

Press **F13 on the machine whose audio you want to move.** Its audio then plays on the other machine's speakers. Press F13 on it again to bring the audio back.

**Shift+F13** pulls the other machine's audio to the one you're on, so you don't have to switch keyboards or a KVM to reach it. Press it again to send that audio back.

With one keyboard on a KVM, the key goes to whichever machine the KVM has selected. So F13 moves that machine's audio, and Shift+F13 brings the other one's here.

| Key | Effect, on the machine that receives the keypress |
| --- | --- |
| **F13** | Send this machine's audio to the other machine, or play it here again |
| **Shift+F13** | Ask the other machine to send its audio here, or to take it back |

- Each machine's speakers play exactly one source:
  - **Sending:** the machine's own speakers are muted at the endpoint. Loopback capture is taken before endpoint mute, so the stream stays at full level.
  - **Receiving:** every other app on the machine's default output is muted, polled every second so apps that start later are caught too, and only the other machine's stream plays. Exactly those sessions are restored when it stops receiving. What was muted is recorded in `rx-muted.txt`, so a crash or restart restores it on the next start. Sessions you had already muted yourself are never touched.
- Only one machine sends at a time. If the other one starts sending, this one goes back to playing locally. Two senders would loop each other's audio back and forth.
- Sending only starts if the other AudioSwitch answers and is connected to this machine's sender. Otherwise you get a balloon and the audio stays put. If the other machine disappears while you're sending, this machine goes back to local after about 15 seconds.
- Tray icon: blue **LO** (playing locally), orange **TX** (sending), green **RX** (playing the other machine's audio). Left-click opens the status window. Right-click has Status..., the send and pull actions, **Preferences** and **Exit**.
- **Preferences > Encrypt audio** (on by default; set it the same on both machines) and **Preferences > Show pairing code...** (shows it and copies it) and **Enter pairing code...** (switches to another code without reinstalling).
- **Preferences > Show notifications** turns Windows notifications for switches and errors on or off. It's off by default and saved per machine in `prefs.txt`. **Preferences > Set hotkey...** (also in the status window) opens a dialog: click the box and press the new key or combination. It shows the matching pull key, and has Save, Reset to F13 and Cancel. The current hotkey is paused while the dialog is open, so pressing it there doesn't switch audio.
- Exit, or a crash followed by restart, unmutes anything AudioSwitch muted.

## Install (on each machine)

1. Download `AudioSwitch-Setup-x.y.z.exe` from the [latest release](https://github.com/wyattgardner/audioswitch/releases/latest). If you like, compare its hash with the SHA-256 that GitHub shows next to the download:

   ```powershell
   (Get-FileHash .\AudioSwitch-Setup-1.2.1.exe -Algorithm SHA256).Hash
   ```

2. Run it on **both** machines. It installs per-user, with no admin rights needed. It asks for:
   - **Pairing code.** On the first machine, choose "use this new code" and press **Copy**. On the second, choose "enter its code" and paste it. On an upgrade, "keep this machine's current code" is preselected. Both machines must have the same code. It's how they recognize each other on the network, and it encrypts the audio and signs every switching command. You can show it again any time from the tray icon: Preferences > Show pairing code.
   - **This machine's hotkey.** Default F13. Shift plus the key becomes pull. Use something like `Ctrl+Alt+F9` if the keyboard has no F13.
   - Then it adds Windows Firewall rules for AudioSwitch's ports (TCP 8080 and 8091, UDP 8092) from the local network. That's one UAC prompt, and only when the rules are missing or wrong. If your firewall is managed elsewhere, decline it, or install silently with `/NoFirewall`.

That's it. Both programs start right away and at every sign-in. The tray icon (blue **LO**) is pinned to the taskbar, and AudioSwitch appears in the Start menu. Opening it from there shows its status window. The exe isn't signed yet, so Windows SmartScreen may warn on first run ("More info", then "Run anyway").

What the installer does:

- Installs to `%USERPROFILE%\Tools\AudioSwitch`: `AudioSwitch.exe`, `NAudio.dll`, `sender\AudioOverIP-headless.exe`, `configure.ps1`, and license files. It's not under `%LOCALAPPDATA%`, because when Claude desktop runs an installer `%LOCALAPPDATA%` is redirected into its own package folder, out of Task Scheduler's sight.
- Writes `local\network.json` (ports only), `local\key.txt` (the pairing code, readable only by your account) and `hotkey.txt` there.
- Registers two per-user logon tasks, "AudioSwitch" and "Audio Over IP sender (headless)". A once-a-minute repeat with "ignore new instance" restarts either one within a minute if it dies.
- Logs to `install.log` in the install folder.

**Upgrade:** run the newer installer. It asks AudioSwitch to quit cleanly, which restores any mutes, replaces the files, keeps your pairing code and hotkey, and restarts everything. Coming from 1.0 or 1.1, the old fixed peer address becomes the "last seen" fallback, and discovery takes over.

**Uninstall:** Settings > Apps > AudioSwitch. It quits AudioSwitch cleanly, removes both logon tasks and the firewall rules (asks for admin), and deletes the install folder.

**Silent install**, for scripts or other admins:

```powershell
.\AudioSwitch-Setup-1.2.1.exe /VERYSILENT /SUPPRESSMSGBOXES [/PairingCode=XXXX-XXXX-...] [/Hotkey=F13] [/NoFirewall]
```

Leave out `/PairingCode` on the first machine. On an upgrade, everything can be left out, and the previous settings are kept. `/PeerHost=<ip or name>` adds an optional fixed fallback address. Nobody needs it on a normal LAN.

### From source

Needs git, Go 1.26 or later, and Windows' built-in .NET Framework 4.x.

```powershell
git clone https://github.com/wyattgardner/audioswitch.git
cd audioswitch
./setup.ps1 [-PairingCode <code from the first machine>] [-Hotkey F13] [-SkipFirewall]
```

This builds both programs (NAudio 1.10.0 from NuGet, hash-pinned; Audio Over IP v0.9.0.1, commit-pinned, plus `sender/headless.patch`) and installs them in the same layout as the installer.

To build the installer itself, you also need [Inno Setup 6](https://jrsoftware.org/isinfo.php): `./build-release.ps1` writes `dist\AudioSwitch-Setup-<version>.exe` and prints its SHA-256. Pushing a `v*` tag that matches `VERSION` makes the Release workflow build it on GitHub and publish the release.

## Checking it works

- **AudioSwitch state:** `%USERPROFILE%\Tools\AudioSwitch\state.txt`, refreshed every second. You want `peer=[<address>, discovered N s ago]`, `receiver=[connected ..., encrypted]` with `bytes=` growing, and `peer-control=[ok]`. `mode=` shows LOCAL, SENDING or RECEIVING.
- **AudioSwitch event log:** `%USERPROFILE%\Tools\AudioSwitch\events.log`. It records every hotkey press, control message in and out, feed and mode change, and suppressed notification, with millisecond timestamps. Compare both machines' logs to see who asked what.
- **Connection health:** the status window's Stream health, Network and Last problem rows, and `health.csv` (one row a minute) next to the exe. Audio goes over TCP, so a lost packet shows up as a **stall** (audio held up, then a burst), a **dropout** (the buffer ran dry: a gap) or a **trim** (the buffer passed 150 ms and was cut: a skip), not as missing frames. UDP probes on port 8092 give the real packet loss and round-trip time. Lots of stalls with lost probes points at the network (Wi-Fi, a busy switch, a VPN). Trims with no stalls and a buffer that creeps up points at clock drift between the two machines' audio devices.
- **Sender log:** `%APPDATA%\ElTheLedge\AudioOverIP\logs\headless-server.log`. It logs the playback device it captures, each client that connects, and "no active playback device" if there's nothing to capture.
- **From the other machine:** `Test-NetConnection <ip> -Port 8080` and `-Port 8091` should both succeed.

### How the machines find each other

Every 3 seconds each AudioSwitch broadcasts a small UDP packet on port 8092 to every local IPv4 subnet. The packet holds its sender and control ports, a timestamp and a one-time nonce, and it's signed with a key derived from the pairing code. A machine accepts only fresh, correctly signed packets from the other install, and uses the address the packet came from. So:

- Changing IPs, a different dock or Wi-Fi, or a new DHCP lease are followed within a few seconds, with no DHCP reservation needed.
- Other AudioSwitch pairs on the same network use other codes and are ignored.
- A spoofed or replayed packet can't take over: the audio is encrypted and every command is signed, so a fake address only stops audio until the real peer's next packet.
- The last address seen is kept in `local\peer-cache.txt`, so a restart reconnects before the first packet arrives.
- It's built for one LAN. Broadcasts don't cross routers, VLANs or VPNs. For an odd setup, `/PeerHost=` (or `peer.host` in `local\network.json`) adds a fixed fallback that's only used while discovery hears nothing.

| Symptom | Likely cause |
| --- | --- |
| `peer=[none, not found yet]` or `receiver=[looking for the other machine on the LAN]` | The other machine isn't running AudioSwitch, has a different pairing code, is on another subnet, or a firewall blocks UDP 8092 |
| `receiver=[offline: ... actively refused]` | The other machine's sender isn't running, or its firewall blocks 8080 |
| `receiver=[sender error 500 ...]` | The other machine has no active playback device |
| `peer-control=[unreachable]` | The other AudioSwitch isn't running, its firewall blocks 8091, the pairing codes differ, or the clocks are more than 2 minutes apart |
| `receiver=[can't decrypt ... pairing codes don't match]` | The machines have different pairing codes. Reinstall one with the other's code. |
| `receiver=[peer sends unencrypted audio ...]` | Encrypt audio is off on the other machine and on here. Set both the same. |
| `pairing-code=MISSING` | No `local\key.txt`. Rerun the installer and enter the other machine's code. |
| `receiver=[offline: ... forbidden by its access permissions ...]` | Something on this PC blocks LAN traffic, often a VPN such as Mullvad with local network sharing off |
| Connected but silent | The sending machine plays to a device other than its default, or nothing is playing |

## Managed machines and EDR

On a company-managed machine, endpoint security such as SentinelOne may quarantine or delete `AudioSwitch.exe` or the headless sender. They're unsigned, they register a global hotkey, they change audio mute state, and they listen on the network. The fix is an allow-list entry from IT. Don't rename, repack or relocate the files to get past it.

What to tell IT about each file:

- **AudioSwitch.exe** (built from `AudioSwitch.cs` in this repo, C#/.NET Framework 4, NAudio 1.10.0)
  - Per-user tray app started by a logon task, with no admin rights and no service.
  - Registers one global hotkey (default F13, plus Shift+F13) through `RegisterHotKey`. It uses no keyboard hook: a new hotkey is picked in a normal dialog window.
  - Connects to the other machine's sender on TCP 8080 (HTTP plus websocket) and plays that audio with NAudio/WASAPI.
  - Listens on TCP 8091 for one-line commands (`SENDING 1|0`, `TOGGLE`, and `QUIT` from this machine only). It rejects any line that isn't signed with the pairing code (HMAC-SHA256 with a timestamp and a one-time nonce). It also connects to the peer's 8091.
  - Sends and listens for LAN discovery packets on UDP 8092: a broadcast every 3 s to each local IPv4 subnet, signed with a key derived from the pairing code.
  - Decrypts the peer's audio (AES-256-CTR plus HMAC-SHA256, keys derived from the pairing code in `local\key.txt`, which only the user's account can read).
  - While sending: mutes this machine's default output endpoint. While receiving: mutes other apps' audio sessions on the default output, and restores them afterwards.
  - Writes only beside itself in `%USERPROFILE%\Tools\AudioSwitch`: state, event log, preferences and hotkey files.
- **AudioOverIP-headless.exe** (built from upstream Audio Over IP v0.9.0.1 plus `sender/headless.patch`, Go)
  - Captures the default playback device with WASAPI loopback and serves it on TCP 8080 to clients on the LAN. No window and no admin rights.
  - Logs to `%APPDATA%\ElTheLedge\AudioOverIP\logs`.

Neither one contacts the internet. The release exes are built by the public GitHub Actions Release workflow from the tagged source, so each release has fixed file hashes IT can allow-list. GitHub lists the installer's SHA-256 on the release page. A build from source makes different hashes, so allow-list by path in that case: `%USERPROFILE%\Tools\AudioSwitch\AudioSwitch.exe` and `...\sender\AudioOverIP-headless.exe`.

## Layout

| Path | What | License |
| --- | --- | --- |
| `AudioSwitch.cs`, `build.ps1` | Tray app and its build | MIT |
| `install/configure.ps1` | Writes config and hotkey, firewall rules, logon tasks, clean stop and uninstall. Shared by the installer and `setup.ps1`. | MIT |
| `installer/AudioSwitch.iss`, `build-release.ps1` | Inno Setup installer and the release build | MIT |
| `setup.ps1` | Build from source and install | MIT |
| `sender/` | Patch adding a headless sender to Audio Over IP, plus build and upstream-check scripts. See [sender/README.md](sender/README.md). | EUPL-1.2 |
| `VERSION`, `CHANGELOG.md` | Release version (stamped into the exe and installer) and release notes | |
| `network.example.json` | Shape of `local\network.json` | MIT |

Third-party components and their licenses are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Audio Over IP is by ElTheLedge, licensed EUPL-1.2, and NAudio 1.10.0 is Ms-PL. The repo stores only the Audio Over IP patch, never upstream source. Release installers include the built sender with its license and the license of every Go module it links.

## Upstream updates

`sender/check-upstream.ps1` test-builds the patch against the newest Audio Over IP release. A weekly GitHub Action runs it and opens an issue when a new release shows up.

## Notes

- Windows only. Tested on Windows 11.
- **Security:** the audio stream is encrypted and authenticated, AES-256-CTR plus HMAC-SHA256, by default. Switching commands and discovery packets are always signed with the pairing code, so the firewall rules only need to allow the local subnet. **Preferences > Encrypt audio** can turn stream encryption off, for example to use a plain Audio Over IP client. It has to match on both machines: a machine that requires encryption refuses an unencrypted stream, and says so in the tray tooltip and `state.txt`. Encryption costs microseconds per audio frame, so it adds no audible latency. The `/getAudioConfig` and `/audioswitch/info` endpoints stay readable on the LAN, but they only reveal the audio format.
- Received audio plays on the receiving machine's default output device as it was when the connection started.
- Quitting from the tray lasts until the watchdog restarts it, within a minute. To stop it for good, disable the scheduled tasks or uninstall.
- The tray menu's first line shows the installed version, and `state.txt` starts with `version=`.
- The exes are unsigned, so SmartScreen or antivirus may complain.
