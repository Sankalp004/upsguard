# UPSGuard - C# port

Native Windows rewrite of UPSGuard in C# / .NET 8 with a WPF UI and a tray
icon. The shipping Python/tkinter implementation lives on the `python` branch
(tag `v1.2.3`); `main` only carries the project README.

## Status: milestone 1 (core)

Implemented:

- Config load/save compatible with the Python build's `config.json`
  (snake_case keys, unknown keys preserved, atomic writes).
- Reachability probes: TCP (80/443), ICMP, ARP MAC identity, optional HTTP
  banner, parallel group probe. Group is "up" if any device answers.
- Detection state machine: poll interval, consecutive-failure threshold,
  confirm recheck, LAN-down grace + policy, partial-outage alerts.
- Shutdown scheduler: shutdown/restart/sleep/hibernate, delay, cancel file,
  `timer.off`, pre-shutdown commands, dry-run.
- Telegram: `sendMessage` alerts and `getUpdates` command loop with owner and
  per-user rights (view / alert / alarm / policy / power / sessions / remote /
  audio / exec / names), presets and aliases.
- Commands in this milestone: `/status`, `/plugs`, `/help`, `/menu`,
  `/cancel`, `/pause`, `/resume`.
- WPF window (state banner, device list, countdown) and a tray icon with
  pause/resume, cancel and exit.
- Single-instance mutex scoped to the data directory.

Not ported yet: audio switching, RDP/stream repair, sessions, `/run`,
DND scheduling, ntfy/webhook/email channels, boot-time SYSTEM monitor,
installer and auto-update.

## Build

```powershell
dotnet build
dotnet test
dotnet run --project src\UPSGuard.App
```

`dotnet run --project src\UPSGuard.App -- --tray` starts hidden in the tray.

## Layout

```
src/UPSGuard.Core     config, probing, detection, Telegram, power actions
src/UPSGuard.App      WPF window, tray icon, wiring
tests/UPSGuard.Tests  xunit tests for config, rights and detection
```

## Data

Installed copies keep config, logs and runtime state in
`%LOCALAPPDATA%\UPSGuard`. Set `UPSGUARD_DATA` to use another directory
(handy for development and tests).

`config.json` is shared with the Python build, so an existing configuration
works unchanged.
