# UPSGuard

UPSGuard watches a mains-powered device on your network - a smart plug, router,
NAS, or anything else that loses power with the room - and powers the PC down
safely when the power fails. If the sensor stops answering, the PC is probably
running on a UPS battery: you get a loud on-screen warning and a configurable
countdown, and can cancel from the PC or from Telegram.

This branch (`csharp-port`) is the **fully native C# / .NET 8
implementation** with a WPF window, a tray icon and no PowerShell, Python or
helper scripts at runtime. It ships as version **1.3.0**. The previous
Python/tkinter implementation is kept on the `python` branch (tag `v1.2.3`);
`main` only carries the project README.

## Features

- **Outage detection** - TCP (80/443), ICMP and ARP MAC identity for one or
  more sensors. You choose each sensor's name. A group is "up" if any device
  answers, so one flaky sensor does not trigger a shutdown.
- **Honest state machine** - consecutive-failure threshold, confirm recheck,
  LAN-down grace and policy, partial-outage alerts, and a single countdown per
  outage. Router reboots and Wi-Fi blips are not treated as a power cut.
- **Power actions** - shutdown, restart, sleep or hibernate after a delay.
  Delivered through `InitiateSystemShutdownExW` / `SetSuspendState`; never
  `shutdown.exe`.
- **Alerts** - Telegram, ntfy, Discord/Slack-style webhooks and SMTP email.
  Undelivered alerts are spooled in `runtime/outbox.jsonl` and retried next
  start.
- **Full-screen warning** - topmost overlay with a live countdown, Cancel and
  Hide. Do Not Disturb silences only the local alarm; remote alerts still go
  out.
- **Telegram control** - a tap-through menu for status, sensors, last exit,
  timer, delay, pause/resume, DND, audio switching, sessions, RDP repair, stream
  repair, power actions and owner-managed per-user rights. Typed commands still
  work, but nothing requires them.
- **Native audio switching** - Core Audio `IMMDeviceEnumerator` + the
  undocumented `IPolicyConfig::SetDefaultEndpoint`, with friendly device names
  from the registry. Device buttons, plus `local` and `stream` shortcuts, for
  game streaming.
- **Sessions and streaming** - list console/RDP sessions, disconnect RDP,
  repair stuck Sunshine/stream helpers outside the console session.
- **Pre-sign-in monitoring** - a SYSTEM boot task runs `--boot-check` at
  startup and every five minutes, and a SYSTEM watchdog task restarts a missing
  headless watcher. Both are registered through Task Scheduler COM, not
  `schtasks.exe`.
- **Settings window** - Sensors, Shutdown, Alerts, General and Logs tabs, with
  secret fields, per-user rights and live apply.
- **Clean uninstall** - the uninstaller stops every process, removes both
  SYSTEM tasks, the Run key, shortcuts and the data folder.

## Requirements

- Windows 10 or 11, x64.
- The published build is **self-contained**: no .NET runtime install is
  required on the target PC.
- Building needs the .NET 8 SDK (or newer) and, for the installer, Inno Setup 6.3
  or newer.

## Build

```powershell
dotnet build
dotnet test
```

Tests cover config compatibility, detection transitions, permissions,
quiet hours, command routing, exit markers, task XML and audio enumeration.

Make the installer payload and compile the installer:

```powershell
dotnet publish src\UPSGuard.App\UPSGuard.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=false `
  -o dist\UPSGuard

& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer.iss
```

`dist\UPSGuard-Setup-1.3.0.exe` is the result. Delete `dist\UPSGuard` before
publishing if it already contains a payload, so stale files cannot be bundled.

## Install

Run the installer. It is **per-user** and installs to
`%LOCALAPPDATA%\Programs\UPSGuard`; no administrator prompt is needed for the
program itself. It offers:

- **Start UPSGuard automatically when I sign in** - the `HKCU` Run key, the
  same value the tray toggle manages.
- **Keep watching before sign-in (SYSTEM task)** - registers `UPSGuard-Boot`
  and `UPSGuard-Watchdog`; this step raises its own UAC prompt.
- an optional desktop shortcut.

Upgrading from the Python 1.2.x build is supported in place: the installer
reuses the same application id, removes the old `_internal` folder and helper
scripts, and replaces the old scheduled tasks. If you prefer a clean slate,
uninstall the Python build first - note that the uninstaller removes
`%LOCALAPPDATA%\UPSGuard`, so back up `config.json` if you want to keep it.

Uninstall from *Settings → Apps*. It runs `UPSGuard.exe --uninstall-cleanup`,
which self-elevates to delete the SYSTEM tasks, then removes the Run key, user
data and program files. If you decline the UAC prompt, the program and data are
removed but the SYSTEM tasks can remain; delete them with an elevated
`UPSGuard.exe --remove-boot` or by re-running the uninstaller.

## Setup after install

1. Open **Settings** from the tray (or run `UPSGuard.exe --settings`).
2. On the **Sensors** tab, enter a name, the sensor's address, or let discovery
   find it. The app learns the device's MAC and can follow it if the router
   hands out a new IP:

   ```powershell
   UPSGuard.exe --discover
   UPSGuard.exe --check
   ```

3. On **Alerts**, enter the Telegram bot token and chat id (see
   [Telegram setup](#telegram-setup)). Send any message to the bot first; then
   `UPSGuard.exe --telegram-id` prints the chat ids it has seen. `owner_id`
   defaults to `chat_id` when empty.
4. Choose the shutdown action, delay and DND schedule on **Shutdown** and
   **Alerts**, and enable the boot monitor on **General** if you want coverage
   at the sign-in screen.
5. Test both paths: **Show test alert** and **Send test notification**.

Config changes are reloaded every five seconds. Telegram credential changes
need a restart because the bot loop owns the connection.

## Command line

| Flag | What it does |
| --- | --- |
| `--tray` | Start hidden in the notification area |
| `--settings` | Open the settings window |
| `--check` | Probe the sensors once and exit |
| `--discover` | Scan the local /24 network(s) for candidate sensors |
| `--status` | Print `runtime/state.json` and the countdown |
| `--cancel` | Abort a pending countdown |
| `--enable` / `--disable` | Turn monitoring on or off until changed |
| `--timer on` / `--timer off` | Enable or disable automatic shutdown |
| `--delay TIME` | Set the shutdown delay (`10m`, `90s`, `600`) |
| `--test-alert [SECONDS]` | Preview the full-screen warning |
| `--test-notify` | Send a test alert to configured channels |
| `--telegram-id` | List chat ids that have messaged the bot |
| `--enable-autosave` | Turn on auto-save in installed VS Code-family editors |
| `--simulate-outage` | Run the outage flow with a fake plug (dry run) |
| `--simulate-outage --really-shut-down` | Same, but allow the power action |
| `--config PATH` | Use another `config.json` |
| `--data DIR` | Use another data folder |
| `--install-boot` / `--remove-boot` | Install/remove the SYSTEM tasks (UAC) |
| `--uninstall-cleanup` | Used by the uninstaller |

`--simulate-outage` shortens the poll interval, confirm window and countdown so
the whole flow can be watched in under a minute.

## Telegram setup

The bot is optional. It gives you remote status, tap-through controls, alerts
and an optional password-protected shell. Do this once.

### 1. Create the bot

1. In Telegram, open **@BotFather** and send `/newbot`.
2. Give it a display name, then a username that ends in `bot`
   (for example `MyUPSGuardBot`).
3. BotFather replies with a token like
   `123456789:AAExampleTokenDoNotShare`. Treat it like a password.
4. Optional: `/setjoingroups` → **Disable** so nobody can add the bot to a
   group, and `/setcommands` is not needed because UPSGuard registers the
   command list itself.

### 2. Find your numeric Telegram user id

The bot only answers accounts on its list, so it needs your numeric id (not
your `@username`).

1. Open your new bot and tap **Start** (or send `/start`).
2. On the PC, run:

   ```powershell
   UPSGuard.exe --telegram-id
   ```

   It prints every id that has messaged the bot recently. Copy the one that is
   yours.
3. If the bot is already configured, you can instead tap
   **Menu → People → My Telegram id**, or send `/whoami`.

`@userinfobot` also reports your id, but the two steps above use only this bot.

### 3. Enter the credentials

Open **Settings → Alerts → Telegram** and fill in:

- **Bot token** - the token from BotFather. The field is hidden by default;
  use **Show** to check it.
- **Chat id** - your numeric Telegram user id.
- **Owner id** - the same id. The owner always has every right and is the only
  person who can add other people.
- **Allowed users / users** - optional; add people later from the bot's
  **People** page. They start with view-only access.
- **Exec password** - optional; see the next step.

Enable Telegram and save. Changes to the token or password need a restart;
other settings apply immediately.

### 4. Generate the optional exec password

The exec password unlocks `/run` shell sessions from Telegram. Use a long
random value that you do not use anywhere else. In PowerShell:

```powershell
-join ((48..57) + (65..90) + (97..122) | Get-Random -Count 24 | ForEach-Object { [char]$_ })
```

Or generate one in a password manager. Paste it into **Exec password** (and
**Admin exec password** only if you want elevated sessions while UPSGuard is
running as administrator). Both fields are hidden by default.

You never need to store the password in the chat: tapping **Shell → Open
session** asks for it once, deletes your password message as soon as it is
read, and wipes the whole conversation when the session closes.

### 5. Test it

- On the PC: tray menu → **Send test message**.
- In Telegram: **Menu → Help → Test alert** shows the real full-screen warning
  on the PC for a few seconds and confirms whether it was displayed.
- Try **Menu → Status** and **Menu → Sensors**.

### Using the bot

Everything is a button. **Menu** shows categories; every screen has **Back**
and **Menu**, and button presses edit the same message instead of filling the
chat with old menus.

```
Status | Sensors
Outage | Alarm & DND
PC sessions | Audio
Shell | People
Power | Help
```

- **Outage** - timer on/off, shutdown delay, stop/resume watching.
- **Sensors** - tap a sensor for its address, MAC and state; rename it or check
  all sensors now.
- **Alarm & DND** - silence 1 h/4 h/until you turn it back on, quiet-hours
  presets, silent vs fully quiet, and whether a real outage still beeps.
- **PC sessions** - live session list, **Disconnect RDP** and **Fix streams**.
- **Audio** - tap a playback device, or use **Local speaker** / **Steam
  stream**.
- **Shell** - open a user or elevated session, toggle read-only, close and
  wipe.
- **People** - owner only: add a numeric id, tap a person, toggle each right.
- **Power** - shut down, restart, sleep or hibernate. Pick a delay, then confirm
  with **Yes**; nothing happens on one tap.

Owner and rights:

- The owner is `owner_id`, falling back to `chat_id`, and always has every
  right. Only the owner can add or change people.
- Additional people live in `notify.channels.telegram.users` with a preset or
  explicit rights: `view`, `alert`, `alarm`, `policy`, `power`, `sessions`,
  `remote`, `audio`, `exec`, `names`.
- `allowed_users` are view-only; `admins` get everything.

Typed commands still work for power users: `/start`, `/menu`, `/status`,
`/sensors` (or `/plugs`), `/last`, `/whoami`, `/help`, `/timer`, `/delay`,
`/pause`, `/resume`, `/dnd`, `/dnd schedule 22:00-07:00`, `/name`, `/alert`,
`/sessions`, `/rdp`, `/rdpfix`, `/streamfix`, `/audio`, `/audio 2`,
`/readonly`, `/run`, `/shutdown`, `/restart`, `/sleep`, `/hibernate`,
`/cancel`, `/users`.

Power actions and RDP/stream repairs use inline buttons and require a second
confirmation. Nothing powers off or restarts without that consent. Telegram
alerts are never suppressed by DND - DND silences only the PC's own alarm.

## Data and files

Everything lives under `%LOCALAPPDATA%\UPSGuard` (or `UPSGUARD_DATA` when set):

| Path | Contents |
| --- | --- |
| `config.json` | Settings, compatible with the Python build's schema |
| `logs\upsguard.log` | Rolling application log |
| `runtime\state.json` | Last state for `--status` |
| `runtime\last-exit.json` | How the previous run ended |
| `runtime\boot-monitor.json` | Boot-monitor PID/ownership |
| `runtime\tray-app.json` | Tray PID/ownership |
| `runtime\outbox.jsonl` | Alerts waiting to be retried |
| `runtime\*.request`, `*.paused`, `timer.off` | Cross-process controls |
| `runtime\last-version.txt` | Last version that announced its changelog |

`config.json` is seeded from the copy next to the exe on first run. Unknown
keys are preserved when the app saves it.

## What the installer changes (and uninstall removes)

| Change | Where | Removed by |
| --- | --- | --- |
| Program files | `%LOCALAPPDATA%\Programs\UPSGuard` | Inno uninstall |
| User data: config, logs, runtime state | `%LOCALAPPDATA%\UPSGuard` | Inno uninstall and `--uninstall-cleanup` |
| Run-key value `UPSGuard` | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | `uninsdeletevalue` and `--uninstall-cleanup` |
| `UPSGuard-Boot` task (SYSTEM, startup + every 5 min) | Task Scheduler root | `--uninstall-cleanup` (self-elevates) |
| `UPSGuard-Watchdog` task (SYSTEM, every 5 min) | Task Scheduler root | `--uninstall-cleanup` (self-elevates) |
| Legacy `UPSGuard-StreamFix` / `UPSGuard-AutoStart` tasks | Task Scheduler root | `--install-boot` / `--uninstall-cleanup` |
| Start-menu and desktop shortcuts, uninstall entry | Start menu / desktop / registry | Inno uninstall |

No services, drivers, firewall rules, machine-wide registry keys or helper
scripts are installed.

## Layout

```
src/UPSGuard.Core    config, probing, detection, power, audio, sessions,
                     Telegram, notifications, boot/tasks, CLI
src/UPSGuard.App     WPF window, tray icon, settings, alert overlay, wiring
tests/UPSGuard.Tests xunit tests
installer.iss        Inno Setup script
```

The runtime is split so the core can be tested without a desktop session:
`UPSGuard.Core` targets `net8.0`, `UPSGuard.App` targets `net8.0-windows` with
WPF and the tray icon.

## Security notes

- The bot token and SMTP password are stored in the per-user `config.json`
  (`%LOCALAPPDATA%`), not in the registry or a machine-wide file.
- Alert text is plain text: markup is stripped before delivery.
- The settings window and Telegram `/users` are owner-only; other users see
  only the rights the owner granted.
- Shutdown and restart always require an explicit confirmation from Telegram
  and honour the countdown's Cancel button and the `cancel.request` file.
- DND affects only the local alarm. Critical remote alerts are still sent,
  unless `keep_critical` is turned off.

## License

MIT - see [LICENSE](LICENSE).
