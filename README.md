# UPSGuard

[![Build and release](https://github.com/Sankalp004/upsguard/actions/workflows/build.yml/badge.svg)](https://github.com/Sankalp004/upsguard/actions/workflows/build.yml)

UPSGuard watches a mains-powered device on your network - a smart plug, router,
NAS, or anything else that loses power with the room - and powers the PC down
safely when the power fails. If the sensor stops answering, the PC is probably
running on a UPS battery: you get a loud on-screen warning and a configurable
countdown, and you can cancel from the PC or from Telegram.

This is the **fully native C# / .NET 8 implementation** (version **1.5.0**): a
WPF window, a tray icon and no PowerShell, Python or helper scripts at runtime.
The previous Python/tkinter build is preserved on the `python` branch (tag
`v1.2.3`).

- [Download and install](#download-and-install)
- [Quick start](#quick-start)
- [Features](#features)
- [Requirements](#requirements)
- [Install](#install)
- [Setup after install](#setup-after-install)
- [Updates, history and diagnostics](#updates-history-and-diagnostics)
- [Telegram setup](#telegram-setup)
- [Using the bot](#using-the-bot)
- [Command line](#command-line)
- [Configuration reference](#configuration-reference)
- [Data and files](#data-and-files)
- [CI and releases](#ci-and-releases)
- [Build from source](#build-from-source)
- [Troubleshooting](#troubleshooting)
- [Security notes](#security-notes)
- [Layout](#layout)
- [Contributing](#contributing)
- [License](#license)

## Download and install

Grab the latest build from the
[releases page](https://github.com/Sankalp004/upsguard/releases/latest):

| File | Use it when |
| --- | --- |
| `UPSGuard-Setup-1.5.0.exe` | Normal install: per-user, Start-menu entry, optional autostart and pre-sign-in monitoring, uninstaller. |
| `UPSGuard-1.5.0-win-x64.zip` | Portable use: extract anywhere and run `UPSGuard.exe`. Nothing is registered until you enable it in the app. |

The published build is **self-contained** - the target PC does not need .NET
installed. Windows 10/11 x64 only.

The binaries are not code-signed, so Windows SmartScreen may show "Windows
protected your PC" on first launch. Choose **More info → Run anyway**. Check the
SHA-256 of the file against `SHA256SUMS.txt` in the release assets if you want to
verify the download.

## Quick start

1. Install (or extract the portable ZIP) and start UPSGuard.
2. On first run the **Settings** window opens. On **Sensors**, type a name and
   the sensor's IP address, or run `UPSGuard.exe --discover` to scan for it.
3. Press **Detect MAC** so the app can follow the device if DHCP moves it.
4. Set the shutdown action, delay and (optionally) quiet hours on **Shutdown**
   and **Alerts**, then **Save**.
5. Press **Test alert** to see the real full-screen warning, and **Test
   notification** to check Telegram/ntfy/webhook/email.
6. Optional but recommended: enable **Watch before sign-in** on **General** so
   an outage at the login screen still counts. This raises one UAC prompt.

The tray icon then sits quietly in the notification area. Right-click it for
status, the DND menu, a manual sensor check, the live log, Settings,
autostart and Exit.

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
- **Outage history and uptime** - every outage, restore, cancellation and power
  action is appended to `runtime/history.jsonl`. Totals (count, time on battery,
  longest outage) and the latest events are shown in Telegram with `/history`
  and on the command line with `--history`.
- **Update check** - once a day the app asks the GitHub releases API whether a
  newer version exists. It never downloads or installs anything: you get the
  version, a link to the release page and a tray notification.
- **Diagnostics bundle** - one ZIP with a summary, a fresh sensor probe, the log
  tail and `config.json` with every token, password, webhook URL, chat id and MAC
  masked, ready to attach to a GitHub issue.
- **Clean uninstall** - the uninstaller stops every process, removes both
  SYSTEM tasks, the Run key, shortcuts and the data folder.

Windows Registry, WMI and Task Scheduler are touched only for the features above
(autostart, audio device names, scheduled tasks). No telemetry is collected and
nothing is sent anywhere except the alert channels you configure.

## Requirements

**To run**

- Windows 10 or 11, x64.
- A sensor on the same network - anything with a stable IP/MAC that loses mains
  power with the room.
- Optional: a Telegram bot, ntfy topic, webhook or SMTP account for remote
  alerts and control.

**To build**

- Windows 10/11 x64.
- .NET 8 SDK (the .NET 10 SDK also builds this project).
- Inno Setup 6.3+ only if you want to compile the installer.

## Install

Run `UPSGuard-Setup-1.4.0.exe`. It is **per-user** and installs to
`%LOCALAPPDATA%\Programs\UPSGuard`; no administrator prompt is needed for the
program itself. It offers:

- **Start UPSGuard automatically when I sign in** - the `HKCU` Run key, the
  same value the tray toggle manages.
- **Keep watching before sign-in (SYSTEM task)** - registers `UPSGuard-Boot`
  and `UPSGuard-Watchdog`; this step raises its own UAC prompt.
- an optional desktop shortcut.

### What the installer changes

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

### Portable use

Extract the ZIP and run `UPSGuard.exe`. Settings still live in
`%LOCALAPPDATA%\UPSGuard`. Use `--data DIR` (or the `UPSGUARD_DATA` environment
variable) to keep everything beside the exe instead. Autostart and the
pre-sign-in tasks are opt-in from the app; nothing is written outside the data
folder until you enable them.

### Upgrading

Run the newer installer over the old one. The AppId is stable, so the program
files are replaced in place while `config.json`, logs and runtime state are
kept. The Python 1.2.x build is detected and must be uninstalled first - back up
`%LOCALAPPDATA%\UPSGuard\config.json` if you want to keep its settings.

### Uninstall

Uninstall from *Settings → Apps*. It runs `UPSGuard.exe --uninstall-cleanup`,
which self-elevates to delete the SYSTEM tasks, then removes the Run key, user
data and program files. If you decline the UAC prompt, the program and data are
removed but the SYSTEM tasks can remain; delete them with an elevated
`UPSGuard.exe --remove-boot` or by re-running the uninstaller.

## Setup after install

1. Open **Settings** from the tray (or run `UPSGuard.exe --settings`).
2. On the **Sensors** tab, press **Scan network...** to open the network
   radar. It lists every device that answers with its address, the DNS name the
   router knows, its hardware address and what it reports, so you can pick the
   sensor that really loses power with the mains (never a device on the UPS
   output - that one stays alive and hides the outage). The command line has the
   same scan:

   ```powershell
   UPSGuard.exe --scan
   UPSGuard.exe --check
   ```

   Press **Detect MAC** after entering an address yourself. UPSGuard then follows
   the device's hardware address, so a router that hands out a new DHCP lease does
   not look like an outage. Add more sensors as a comma-separated list; the
   group is up while any sensor answers. The main window shows each sensor's DNS
   name next to its address, so you can see at a glance which plug is watched.
3. On **Alerts**, enter the Telegram bot token and chat id (see
   [Telegram setup](#telegram-setup)). `owner_id` defaults to `chat_id` when
   empty.
4. Choose the shutdown action, delay and DND schedule on **Shutdown** and
   **Alerts**, and enable the boot monitor on **General** if you want coverage
   at the sign-in screen.
5. Test both paths: **Test alert** and **Test notification**.

Config changes are reloaded every five seconds. Telegram credential changes
need a restart because the bot loop owns the connection.

## Updates, history and diagnostics

### Updates

UPSGuard asks the GitHub releases API once a day whether a newer version exists.
The check is read-only: the app never downloads or installs an update, and it
respects GitHub's rate limit. A failed check is just a status line - monitoring
keeps running.

Where to see it:

- The tray menu shows **Update available: vX.Y.Z**; choosing it opens the release
  page (or checks now when nothing is known yet).
- **Settings → General → Updates** has the same status, **Check now** and
  **Open release page**.
- In Telegram, **Menu → Help → Updates** or `/update` shows the installed
  version, the last check and a link button. **Check now** refreshes it.
- `UPSGuard.exe --update-check` prints the result and exits.

The last result is cached in `runtime/update-check.json`, so the status survives
a restart. To upgrade, download the installer from the release page and run it
over the old version - `config.json` and history are kept.

### Outage history and uptime

`runtime/history.jsonl` is an append-only journal. Each line records one event:
app start and stop, an outage, a partial outage (some sensors missing), a
restore with its duration, a cancellation, or a power action. It is written
immediately, so an unclean exit does not lose the outage that caused it. The
file is trimmed to the newest 2000 entries.

```powershell
UPSGuard.exe --history      # totals and the last 15 events
UPSGuard.exe --history 50   # a longer tail
```

The same summary is in Telegram: **Menu → History** or `/history`, with outage
count, partial alerts, cancellations, total and longest time on battery, this
run's uptime and the latest events. `/status` and `/last` also show how long the
current run has been up.

### Diagnostics bundle

**Settings → General → Support → Save diagnostics bundle...** (or
`UPSGuard.exe --diagnostics [PATH]`) writes one ZIP containing:

- `summary.txt` - version, OS, elevation, task and autostart state, monitoring
  settings, a live sensor probe and the data-folder listing;
- `config.redacted.json` - `config.json` with every bot token, password,
  webhook URL, ntfy topic, chat id, user id and MAC address masked;
- `logs/upsguard.log` - the last 400 lines, with MAC addresses masked;
- runtime state (`state.json`, `last-exit.json`, boot-monitor and tray markers).

Secrets are replaced with `***redacted***`; chat ids keep only their last four
digits, email addresses keep the first letter and MAC addresses keep their last
byte. The ZIP is written to your Desktop by default and is never uploaded
anywhere - attach it to a GitHub issue yourself.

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
   yours. This command reads pending Telegram updates, so stop the tray app
   first if the bot is already running, and message the bot again if the list is
   empty.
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

- On the PC: tray menu → **Send test message to phone**.
- In Telegram: **Menu → Help → Test alert** shows the real full-screen warning
  on the PC for a few seconds and confirms whether it was displayed. The alert
  only appears on a signed-in desktop; a session-0 boot monitor reports that it
  cannot show one.
- Try **Menu → Status** and **Menu → Sensors**.

## Using the bot

Everything is a button. **Menu** shows categories; every screen has **Back**
and **Menu**, and button presses edit the same message instead of filling the
chat with old menus.

```
Status | Sensors
Outage | Alarm & DND
PC sessions | Audio
Shell | People
Power | History | Help
```

- **Status** - current state, sensor group, last exit, countdown and version.
- **History** - outage count, total and longest time on battery, this run's
  uptime and the latest events, each with its duration.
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
- **Help** - the command list plus **History** and **Updates**. **Updates** shows
  the installed version, the last check and an **Open release page** link; it
  never installs anything.

Owner and rights:

- The owner is `owner_id`, falling back to `chat_id`, and always has every
  right. Only the owner can add or change people.
- Additional people live in `notify.channels.telegram.users` with a preset or
  explicit rights: `view`, `alert`, `alarm`, `policy`, `power`, `sessions`,
  `remote`, `audio`, `exec`, `names`.
- `allowed_users` are view-only; `admins` get everything.

Typed commands still work for power users: `/start`, `/menu`, `/status`,
`/sensors` (or `/plugs`), `/last`, `/history`, `/update`, `/whoami`, `/help`, `/timer`, `/delay`,
`/pause`, `/resume`, `/dnd`, `/dnd schedule 22:00-07:00`, `/name`, `/alert`,
`/sessions`, `/rdp`, `/rdpfix`, `/streamfix`, `/audio`, `/audio 2`,
`/readonly`, `/run`, `/shutdown`, `/restart`, `/sleep`, `/hibernate`,
`/cancel`, `/users`.

Power actions and RDP/stream repairs use inline buttons and require a second
confirmation. Nothing powers off or restarts without that consent. Telegram
alerts are never suppressed by DND - DND silences only the PC's own alarm.

## Command line

Run `UPSGuard.exe` with no arguments to start the tray app, or use these
switches. The exe is a GUI binary, so it attaches to the calling terminal when
it has console output.

| Flag | What it does |
| --- | --- |
| `--tray` | Start hidden in the notification area |
| `--settings` | Open the settings window (asks the running instance) |
| `--check` | Probe the sensors once and exit |
| `--discover` | Scan the local /24 network(s) for candidate sensors |
| `--scan` | Full network radar: every device with DNS name, MAC and identity |
| `--status` | Print `runtime/state.json` and the countdown |
| `--cancel` | Abort a pending countdown |
| `--enable` / `--disable` | Turn monitoring on or off until changed |
| `--timer on` / `--timer off` | Enable or disable automatic shutdown |
| `--delay TIME` | Set the shutdown delay (`10m`, `90s`, `600`) |
| `--test-alert [SECONDS]` | Preview the full-screen warning |
| `--test-notify` | Send a test alert to configured channels |
| `--telegram-id` | List chat ids that have messaged the bot |
| `--history [N]` | Print outage totals and the last N events |
| `--update-check` | Ask GitHub for the latest release and exit |
| `--diagnostics [PATH]` | Write a shareable, secret-masked diagnostics ZIP |
| `--enable-autosave` | Turn on auto-save in installed VS Code-family editors |
| `--simulate-outage` | Run the outage flow with a fake plug (dry run) |
| `--simulate-outage --really-shut-down` | Same, but allow the power action |
| `--config PATH` | Use another `config.json` |
| `--data DIR` | Use another data folder |
| `--install-boot` / `--remove-boot` | Install/remove the SYSTEM tasks (UAC) |
| `--uninstall-cleanup` | Used by the uninstaller |
| `--boot`, `--boot-check`, `--watchdog` | Internal: pre-sign-in monitor, startup check and liveness watchdog used by the scheduled tasks |

`--simulate-outage` shortens the poll interval, confirm window and countdown so
the whole flow can be watched in under a minute.

## Configuration reference

`config.json` keeps the Python build's schema, so an existing file keeps
working. Unknown keys are preserved when the app saves it. Use the Settings
window for every day-to-day change; `--config PATH` is there for advanced or
scripted setups.

### `plug`

| Key | Default | Meaning |
| --- | --- | --- |
| `host` | `""` | Primary sensor address (IP or hostname) |
| `extra_hosts` | `[]` | Additional sensors in the same group |
| `labels` | `{}` | Per-host display names |
| `macs` | `{}` | Per-host MAC addresses |
| `ports` | `[80, 443]` | TCP ports that count as "answering" |
| `mac` | `null` | Learned MAC of the primary sensor |
| `track_by_mac` | `true` | Follow the sensor when DHCP changes its IP |
| `ping_enabled` | `true` | Also send ICMP pings |
| `timeout_seconds` | `1.5` | Per-probe timeout |

The group is reachable while **at least one** sensor answers.

### `detection`

| Key | Default | Meaning |
| --- | --- | --- |
| `poll_interval_seconds` | `10` | Time between checks |
| `failure_threshold` | `3` | Consecutive failed checks before an outage is declared |
| `confirm_recheck_seconds` | `8` | Extra confirmation recheck after the threshold |
| `reference_hosts` | `[]` | Hosts used to tell "sensor down" from "whole LAN down" |
| `network_down_policy` | `shutdown` | `shutdown`, `alert` or `ignore` when the LAN itself looks down |
| `lan_down_grace_seconds` | `120` | How long a LAN-wide failure is tolerated |
| `cancel_snooze_seconds` | `300` | Quiet period after a cancelled countdown |
| `partial_alert_seconds` | `600` | Delay before a partial-outage notice |

### `shutdown`

| Key | Default | Meaning |
| --- | --- | --- |
| `mode` | `shutdown` | `shutdown`, `restart`, `sleep` or `hibernate` |
| `delay_seconds` | `600` | Countdown before the power action |
| `final_grace_seconds` | `30` | Extra grace before the action runs |
| `cancel_on_restore` | `true` | Cancel when the sensor comes back |
| `force` | `false` | Force-close applications |
| `comment` | built-in | Message shown to Windows |
| `pre_shutdown_commands` | `[]` | One command per line, run before power-off |

### `notify`

| Key | Default | Meaning |
| --- | --- | --- |
| `enabled` | `true` | Master switch for local + remote alerts |
| `beep_seconds` | `5` | Local beep length |
| `repeat_every_seconds` | `180` | Reminder interval (`0` = never) |
| `desktop_overlay` | `true` | Show the full-screen warning |
| `announce_startup` | `true` | Telegram message when UPSGuard starts |
| `announce_shutdown` | `true` | Message just before power-off |
| `announce_session_end` | `true` | Report Windows shutdowns, restarts and logoffs |
| `timeout_seconds` | `8` | Per-channel HTTP timeout |
| `retries` | `3` | Delivery retries per alert |
| `readonly` | `false` | Reject remote control, alerts only |
| `dnd.enabled` | `false` | Enable scheduled quiet hours |
| `dnd.start` / `dnd.end` | `22:00` / `07:00` | Quiet window (`HH:MM`) |
| `dnd.days` | `[]` | Days the window applies to (`0` = Monday) |
| `dnd.mode` | `silent` | `silent` or `quiet` (fully quiet) |
| `dnd.keep_critical` | `false` | Still beep on a real outage during DND |
| `channels.telegram` | - | `enabled`, `bot_token`, `chat_id`, `owner_id`, `exec_password`, `exec_admin_password`, `users`, `names`, `allowed_users`, `admins`, `allow_cancel` |
| `channels.ntfy` | - | `enabled`, `server`, `topic`, `priority` |
| `channels.webhook` | - | `enabled`, `url`, `format` (`discord`, `slack`, `generic`) |
| `channels.email` | - | `enabled`, `host`, `port`, `starttls`, `ssl`, `username`, `password`, `from`, `to` |

### Other keys

| Key | Default | Meaning |
| --- | --- | --- |
| `logging.level` | `INFO` | `DEBUG`, `INFO`, `WARN` or `ERROR` |
| `logging.dir` | `logs` | Log folder, relative to the data folder |
| `dry_run` | `false` | Detect and alert but never power off |

## Data and files

Everything lives under `%LOCALAPPDATA%\UPSGuard` (or `UPSGUARD_DATA` when set):

| Path | Contents |
| --- | --- |
| `config.json` | Settings, compatible with the Python build's schema |
| `logs\upsguard.log` | Rolling application log |
| `logs\boot.log` | Pre-sign-in monitor log |
| `logs\watchdog.log` | Watchdog restarts |
| `runtime\state.json` | Last state for `--status` |
| `runtime\last-exit.json` | How the previous run ended |
| `runtime\boot-monitor.json` | Boot-monitor PID/ownership |
| `runtime\tray-app.json` | Tray PID/ownership |
| `runtime\outbox.jsonl` | Alerts waiting to be retried |
| `runtime\history.jsonl` | Append-only outage, restore and cancel journal |
| `runtime\update-check.json` | Cached result of the last GitHub release check |
| `runtime\quiet.json` | Current DND mute state |
| `runtime\*.request`, `*.paused`, `timer.off` | Cross-process controls |
| `runtime\last-version.txt` | Last version that announced its changelog |

`config.json` is seeded from the copy next to the exe on first run. The app
writes config atomically and keeps timestamped `.bak-*` copies before
rewriting.

## CI and releases

`.github/workflows/build.yml` builds and tests every push to `main` and every
pull request. On `main` it also publishes:

- `UPSGuard-<version>-win-x64.zip` - the self-contained portable build.
- `UPSGuard-Setup-<version>.exe` - the Inno Setup installer.

Both are attached to the workflow run in the **Actions** tab. Push a tag such as
`v1.5.0` and the same workflow creates a GitHub Release with those two files and
generated notes. The workflow refuses a tag whose version does not match
`AppPaths.AppVersion`.

To cut a release:

1. Bump `AppVersion` in `src/UPSGuard.Core/AppPaths.cs` and `#define AppVersion`
   in `installer.iss`.
2. Add a matching entry to `src/UPSGuard.Core/Lifecycle/Changelog.cs` - it is
   sent to Telegram once when the running version changes.
3. Run `dotnet test`, commit, and push to `main`.
4. Tag and push:

   ```powershell
   git tag v1.5.0
   git push origin v1.5.0
   ```

## Build from source

```powershell
git clone https://github.com/Sankalp004/upsguard.git
cd upsguard
dotnet build
dotnet test
```

Tests cover config compatibility, detection transitions, permissions, quiet
hours, command routing, exec-session privacy, exit markers, task XML and audio
enumeration.

Make the installer payload and compile the installer:

```powershell
dotnet publish src\UPSGuard.App\UPSGuard.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=false `
  -o dist\UPSGuard

& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer.iss
```

`dist\UPSGuard-Setup-1.5.0.exe` is the result. Delete `dist\UPSGuard` before
publishing if it already contains a payload, so stale files cannot be bundled.

## Troubleshooting

Start with the log: `%LOCALAPPDATA%\UPSGuard\logs\upsguard.log`. The tray's
**Live log** window and **Open log folder** open it directly.

**The bot does not answer.** Check that Telegram is enabled, the bot token and
chat id are correct, and the log says `Telegram command loop started`. Only one
copy may poll a token: a second launch of the same install only shows the
existing window. Token changes need a restart. If `--telegram-id` prints
nothing, send the bot a message first and run it again (stop the tray first so
it does not consume the update).

**The test alert does not appear.** The overlay is shown on the signed-in
desktop only. The SYSTEM boot monitor in session 0 has no desktop; the bot now
reports that instead of claiming success. Test from the tray, or from Telegram
while signed in and unlocked.

**A sensor reports an outage although the network is fine.** Run
`UPSGuard.exe --check`. ICMP may be blocked, so make sure port 80/443 is open on
the device, or raise `timeout_seconds`. A device on another VLAN or guest
network will not answer. If the IP changed, press **Detect MAC** once; after
that, `track_by_mac` follows the hardware address.

**Pre-sign-in monitoring is not active.** Open Task Scheduler as administrator
and look for `UPSGuard-Boot` and `UPSGuard-Watchdog`. Re-register them with an
elevated `UPSGuard.exe --install-boot`, and check `logs\boot.log`.

**The countdown will not cancel.** Use the overlay's **Cancel** button, the
tray's **Cancel pending shutdown**, `UPSGuard.exe --cancel`, or the Telegram
**Cancel** button. A cancel starts a five-minute snooze
(`cancel_snooze_seconds`) before a new countdown can begin.

**Audio switching does nothing.** List the devices with `/audio` or the **Audio**
screen; numbering follows the current device list and changes when devices are
plugged in. Refresh and tap the device again.

**Session names are garbled.** Fixed in 1.3.0 (the WTS calls now use Unicode).
Update to the latest release.

**Nothing powers off.** Check `dry_run`, the timer toggle, and
`cancel_on_restore` if the sensor came back. DND never blocks the shutdown, only
the local alarm.

**I declined the UAC prompt.** Autostart and the app still work; the two SYSTEM
tasks are missing. Re-run the installer, tick the boot-monitor task, or run an
elevated `UPSGuard.exe --install-boot`.

## Security notes

- The bot token, exec passwords and SMTP password are stored in the per-user
  `config.json` under `%LOCALAPPDATA%`, not in the registry or a machine-wide
  file. The Settings window hides every secret behind **Show**.
- Alert text is plain text: markup is stripped before delivery.
- The settings window and Telegram **People** page are owner-only; other people
  see only the rights the owner granted. `allowed_users` are view-only.
- `/run` asks for the exec password in chat, deletes the password message as
  soon as it is read, and wipes the session's prompts, commands and replies when
  it closes or expires. Choose a unique, long password.
- Shutdown and restart always require an explicit confirmation from Telegram
  and honour the countdown's Cancel button and the `cancel.request` file.
- DND affects only the local alarm. Critical remote alerts are still sent,
  unless `keep_critical` is turned off.
- Pre-shutdown commands and `/run` execute with the signed-in user's rights.
  Only add commands and passwords you trust.

## Layout

```
src/UPSGuard.Core    config, probing, detection, power, audio, sessions,
                     Telegram, notifications, boot/tasks, CLI
src/UPSGuard.App     WPF window, tray icon, settings, alert overlay, wiring
tests/UPSGuard.Tests xunit tests
.github/workflows    build, test, package and release pipeline
installer.iss        Inno Setup script
```

The runtime is split so the core can be tested without a desktop session:
`UPSGuard.Core` targets `net8.0`, `UPSGuard.App` targets `net8.0-windows` with
WPF and the tray icon.

## Contributing

Issues and pull requests are welcome.

- Keep the runtime native: no PowerShell, Python or helper executables. Win32
  and COM only (plus user-configured pre-shutdown commands and `/run`, which are
  the user's own).
- `dotnet build` and `dotnet test` must pass; the suite is the safety net for
  the detection state machine and the bot screens.
- Match the existing style, keep public behaviour documented here, and add a
  changelog entry for user-visible changes.
- Do not commit `config.json`, logs, `dist/` or tokens. `.gitignore` already
  covers them.

## License

MIT - see [LICENSE](LICENSE).
