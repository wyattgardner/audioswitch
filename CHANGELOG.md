# Changelog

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
