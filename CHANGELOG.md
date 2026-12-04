# Changelog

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
