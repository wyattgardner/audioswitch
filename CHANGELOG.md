# Changelog

## [1.3.4] - 2026-12-22

- **Audio keeps its priority on a busy PC.** The scheduled tasks used Task Scheduler's default priority (7), which runs both programs with below-normal CPU, low disk and low memory priority, so heavy apps could stall them long enough to drop frames. The installer now registers both tasks at priority 3 (above normal). No program code changed. An existing install picks this up when it's reinstalled.

## [1.3.3] - 2026-12-09

Changing the default playback device no longer breaks the stream. Update both the sender and AudioSwitch on both machines.

- **Sender follows the default device.** It checks the default playback device every second (was every 10 s, and only logged it). When it changes, every stream that asked for "default" is ended with a websocket close, so its receiver reconnects at once and captures the new device in that device's format. Reopening capture under an open stream would keep sending in the old format, which the receiver only learns when it connects.
- **Sender recovers from capture errors.** A capture read error (such as `AUDCLNT_E_DEVICE_INVALIDATED`) used to end capture while the receivers' sockets stayed open and silent. They only noticed after a 60 s receive timeout. Now the dead session is retired and its streams are closed. The same goes for a removed device. A client's cleanup no longer touches a newer session for the same device.
- **Receiver reconnects fast.** After a working stream ends, the first retry is after 300 ms, then every second for 5 tries, then every 3 s as before.
- **Receiver follows its own output device.** AudioSwitch listens for Windows' default output change (`IMMNotificationClient`) and reconnects, which reopens playback on the new device. It also reconnects if the output device fails while playing, or if trims keep coming (3 within 2 s, spread over at least 250 ms), which means the output isn't playing. A backlog burst after a stall doesn't count.
- In send mode, the endpoint mute moves to the new default device. In receive mode, apps muted on the old device are unmuted (restore now checks every output device) and apps on the new one are muted.

## [1.3.2] - 2026-12-09

- `health.csv` from an older version (other columns) is moved to `health-old-columns.csv` and a new file is started, so a file never mixes column sets. 1.3.1 kept appending 24-column rows under the 20-column 1.3.0 header.
- `sender\build-sender.ps1 -OutDir` with a relative path put the exe inside its temp clone, which was then deleted. Relative `-OutDir` and `-LicensesDir` are now resolved against the current folder first.
- No sender code change: a 1.3.1 sender is current.

## [1.3.1] - 2026-12-09

- **Sender capture fix.** The headless sender asked Windows for a 10 ms loopback capture buffer, so any time its capture loop ran a few ms late, Windows overwrote audio before it was read. That audio was lost outright, with no burst for the receiver to notice. The buffer is now 200 ms. In loopback mode that adds no latency, because packets are still read the moment they're ready.
- The capture loop waits on the audio engine's "data ready" event (with a 20 ms fallback) instead of polling every 1 ms.
- **Sender loss counters.** The sender counts capture gaps (packets Windows flagged as overwritten) and dropped frames (a client's send queue was full because its websocket writes were blocked), reports them on `/audioswitch/info`, and logs a line for any minute with losses. One capture gap when a stream starts is normal.
- AudioSwitch reads both senders' counters every 10 s. The status window has a **Senders** row, `events.log` gets a `health:` line when either sender loses audio, `state.txt` shows `peer-sender=` and `own-sender=`, and `health.csv` gains four columns. A 1.3.0 or older sender shows as "not reported".
- Both the sender and AudioSwitch changed: update both on both machines.

## [1.3.0] - 2026-12-09

- **Connection health monitor.** The status window has three new rows: Stream health, Network and Last problem. They show the last full minute and totals since start. Audio rides TCP, so a lost packet never drops audio outright: TCP resends it and everything behind it waits. AudioSwitch now counts what you actually hear:
  - **stall:** frames stop, then the held-up audio lands in a burst. A pause that resumes at the normal rate is the source going quiet and isn't counted.
  - **dropout:** the playback buffer ran dry during a stall, so there was a gap in the sound (with its length).
  - **trim:** the buffer passed 150 ms and the backlog was thrown away to keep latency down, an audible skip.
  - **buffer:** current, average and max playback buffer, which is the latency AudioSwitch adds on top of the 50 ms output buffer.
- **UDP probes.** Once a second each machine sends a signed probe to the other's discovery port (UDP 8092, already allowed by the firewall rules) and times the reply. That's real packet loss and round-trip time on the LAN path. A 1.2 peer doesn't answer and the status window says so instead of reporting loss. The switching heartbeat's round trip and unanswered count are tracked too.
- **health.csv** next to the exe gets one row a minute (stalls, dropouts, trims, buffer, probe loss and RTT, control RTT, and this PC's TCP retransmits) for spotting patterns over hours. Capped at 1 MB.
- `events.log` gets a `health:` line for each stall while playing (and any over 500 ms otherwise), each trim, a dropped stream, 3+ lost probes in a row, and a LAN round trip over 50 ms. `state.txt` gains `health=[...]`.
- **Open logs** button in the status window.

## [1.2.1] - 2026-12-04

- **Status window.** Left-clicking the tray icon, choosing Status... in its menu, or opening AudioSwitch again (Start menu or the exe) shows a window with the mode, the other machine, the stream and link status, the hotkeys and the pairing code. Its buttons send, pull, copy the code or enter a new one. Opening AudioSwitch while it runs used to do nothing visible.
- **Tray icon pinned.** The installer pins the icon so Windows 11 doesn't hide it under "^". There's also a Start menu shortcut.
- **Enter pairing code...** in the tray menu (and the status window) switches the code without reinstalling. The sender picks it up within 5 s.
- **Installer pairing page.** Choose "keep this machine's current code", "this is the first machine: use this new code" (with a Copy button), or "the other machine already has AudioSwitch: enter its code". The new code is generated securely when the page opens.
- **No firewall page.** The installer adds the local-subnet rules with a single UAC prompt, and only when they're missing or wrong. `/NoFirewall` skips it.
- Left-click on the tray icon now opens the status window instead of sending. The hotkey, the menu and the window's button still send.
- **Set hotkey dialog.** Preferences > Set hotkey... (and the status window) opens a window: press the new key or combination, see the matching pull key, then Save, Reset to F13 or Cancel. The current hotkey is paused while it's open. This replaces the 20-second capture prompt, and AudioSwitch no longer uses a low-level keyboard hook at all.

## [1.2.0] - 2026-12-04

- **No more IP addresses.** The two machines find each other on the LAN. Every 3 s each one broadcasts a UDP packet (port 8092) signed with the pairing code, and the peer's address is taken from the packet. IP changes, a different dock or Wi-Fi, and new DHCP leases are followed within seconds, and no DHCP reservation is needed. Other pairs on the same LAN are ignored, and stale or replayed packets are rejected.
- The installer no longer asks for the other machine's address, only the pairing code and hotkey. `/PeerHost=` remains as an optional fixed fallback for scripted installs, used only while discovery hears nothing.
- The last discovered address is cached (`local\peer-cache.txt`) for an instant reconnect after a restart. Upgrading from 1.0 or 1.1 moves the old fixed address into that cache.
- Firewall rules now allow the local subnet (TCP 8080, TCP 8091, UDP 8092) instead of one fixed address, since everything on them is encrypted or signed.
- Control messages are no longer filtered by source address. The signature is the check, so a peer that changes address keeps working.
- `state.txt` shows where the peer address came from (`peer=[..., discovered N s ago | last seen | configured]`).

## [1.1.0] - 2026-12-04

- **Encrypted audio, on by default.** Each audio frame is encrypted with AES-256-CTR and authenticated with HMAC-SHA256, using keys derived from a pairing code both machines share. Preferences > Encrypt audio turns it off. Set it the same on both machines. A machine that requires encryption refuses an unencrypted stream instead of playing it. The overhead is microseconds per frame.
- **Signed switching commands.** Every message on the control port (8091) is signed with the pairing code, carries a timestamp and a one-time nonce, and replies are signed too. Unsigned, wrong-key, stale or replayed messages are rejected and logged.
- **Pairing code.** The installer generates one on the first machine and shows it, and you enter it on the second (or pass `/PairingCode=`). It's stored in `local\key.txt`, readable only by your account. Preferences > Show pairing code shows it again and copies it.
- Clearer receiver status for a mismatched code, an unencrypted peer, a missing code, and LAN traffic blocked on this PC (for example by a VPN).
- One AudioSwitch instance per install folder (was one per user).
- Upgrading from 1.0.0: install 1.1.0 on both machines. On the first, leave the pairing code blank. On the second, enter the code the first one shows. 1.0.0 and 1.1.0 can't talk to each other.

## [1.0.0] - 2026-11-24

First release.

- Two-way audio switching between two Windows machines on one LAN. F13 sends this machine's audio to the other machine, and Shift+F13 pulls the other machine's audio here. The hotkey is configurable per machine.
- Strict one-source switching: the sending machine mutes its own output endpoint, which loopback capture ignores, and the receiving machine mutes every other app until it stops receiving. Mutes are restored on exit or on the next start after a crash. Apps you muted yourself are never touched.
- Only one machine sends at a time, and a sender falls back to playing locally if the other machine stops answering for about 15 s.
- Headless Audio Over IP sender: v0.9.0.1 plus a patch, which adds a windowless build, a COM fix for `/getAudioConfig`, the `S_FALSE` fix and playback-device logging.
- Windows installer (per-user, no admin except for the optional firewall rules), with logon tasks plus a one-minute watchdog for both programs, and a clean shutdown on upgrade and uninstall.
- Tray icon with LO/TX/RX states, Preferences (notifications off by default, Set hotkey...), `state.txt` and `events.log` for troubleshooting.

Known gaps: PC to laptop and the 15 s peer-loss fallback haven't been tested between two real machines yet. Laptop to PC and crash recovery have.
