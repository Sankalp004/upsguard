# UPSGuard

Watches smart plugs that sit on raw mains power. When the mains fails, the plugs
go dark and disappear from the LAN, and this PC - running on UPS battery - shows
an unmissable full-screen alert, pushes a Telegram message to your phone, waits
for a configurable grace period, then shuts itself down cleanly.

Built for a remote-access setup: the PC is driven over Sunshine/Moonlight, so the
warning has to be visible *on the screen you are looking at*, and the alert has to
reach your phone in case the stream is what dies first.

---

## How it works

```
 wall AC ──► [ 16A smart plug ] ──wifi──┐
                                        ├──► WiFi router ──► this PC
 wall AC ──► [ UPS ] ──►┬──► this PC    │     (both on UPS)
                        └──► WiFi router

 mains fails ──► sensor dies ──► probes fail ──► confirm ──► alert ──► shutdown
```

The sensor must be plugged into **raw wall AC**. A plug on the UPS output stays
powered during a blackout and would hide the very outage it is meant to detect.

1. Every `poll_interval_seconds` (10 s) each configured plug is probed over TCP
   and ICMP in parallel.
2. A miss is retried once with a longer timeout, so a WiFi plug that was idle is
   not mistaken for a power cut.
3. `failure_threshold` consecutive misses (~30 s) puts it in *suspect* state, then
   a confirmation probe runs after `confirm_recheck_seconds`.
4. **An outage is only declared when every monitored plug is unreachable.**
   Monitor **wall-powered plugs only**. Never add a plug on the UPS output: it
   stays alive during a blackout and would hide the outage. A second wall-powered
   plug is optional; with a single sensor, a long WiFi dropout on that plug looks
   like an outage (the slow retry and confirmation recheck absorb short ones).
5. A router reboot takes down the plugs, the gateway *and* the internet at once,
   which looks like a power cut. When the whole LAN is down too, the outage must
   persist for `lan_down_grace_seconds` (120 s) before counting down, so a reboot
   can finish first. A real outage still shuts the PC down after that wait.
6. If one plug stays unreachable while the other keeps answering, monitoring
   continues with half the coverage. After `partial_alert_seconds` (600 s) one
   “Plug missing - protection reduced” Telegram/tray warning is sent, so a dead
   circuit or a plug switched off is not silently ignored.
7. On confirmation: full-screen topmost alert + beeps, Telegram push with a
   **Cancel shutdown** button, and the countdown starts (`delay_seconds`, 600).
8. A manual Cancel starts a `cancel_snooze_seconds` (300 s) quiet period, so a
   still-down router does not re-arm the alarm ~30 s later. Once the snooze ends,
   a genuine outage alarms and counts down again.
9. If the plugs return before the deadline, the countdown cancels automatically
   (without a snooze, so an immediate real outage is not missed).
10. At the deadline: a final "shutting down now" push is sent (with retries, before
    the network dies), pre-shutdown hooks run, then Windows powers down with
    `final_grace_seconds` for applications to close.

State lives in `%LOCALAPPDATA%\UPSGuard\runtime\state.json`, so a crash or reboot
mid-countdown resumes instead of silently forgetting.

---

## Install

Run the installer (`dist\UPSGuard-Setup-1.2.1.exe`), or build it yourself:

```powershell
cd E:\Opencode\Test\upsguard
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

The installer is per-user (no admin prompt), installs to
`%LOCALAPPDATA%\Programs\UPSGuard`, and offers:

* **Start UPSGuard automatically when I sign in** (Run key, same value the tray
  toggles)
* **Keep watching before sign-in** (the `UPSGuard-Boot` task; it needs one
  administrator approval during setup)
* optional desktop shortcut
* an uninstaller in *Settings → Apps* that removes the program, the data
  folder, the Run key and every scheduled task the app created

### The tray app

Clicking **UPSGuard** in the Start menu or Windows Search opens the settings
window. Launching it while it is already running brings that same window to the
front; it never stacks a second copy. The autostart entry uses `--tray`, so
signing in only puts the icon in the notification area.

Double-clicking the exe shows a tray icon. Right-click it for:

| Item | What it does |
| --- | --- |
| *(status line)* | `P116M (192.168.1.3) - online`, or the live countdown |
| **Watch for power loss** | Enable/disable monitoring. Disabled = no shutdown, ever. |
| **Auto-shutdown timer** | On: an outage powers the PC down. Off: it still alerts, but never powers off. |
| **Full-screen alert** | Turn the local screen warning on/off. **Telegram keeps working either way.** |
| **Alarm DND (this PC)** | Quiet-hours schedule, or silence the loud alarm for 30 min / 1 h / 4 h, until you unmute, or completely (no toast). Telegram never stops. |
| **Shutdown after** | Grace period (2/5/10/15/30/60 min) before the shutdown. |
| **Cancel pending shutdown** | Stop an active countdown (also aborts a queued Windows shutdown) |
| **Check plug now** | Immediate probe, per-plug result in a notification |
| **Send test message to phone** | Prove the Telegram path end to end |
| **Settings...** | The full GUI (double-click the tray icon) - no JSON editing |
| **Live log** | Colour-coded log window that follows the file live |
| **Open log folder / Open config file** | Escape hatches for support |
| **Start with Windows** | Toggle the Run key |
| **Restart if it stops (5 min check)** | Install/remove a per-user task that restarts the app if it has gone. No UAC. |
| **Watch before sign-in (boot monitor, admin)** | Install/remove the SYSTEM boot task that keeps watching at the login screen. Asks for UAC. |
| **Exit** | Quit; monitoring stops with it (the watchdog respects a deliberate Exit) |

Disabling is persistent: the state file survives restarts until you re-enable it,
and disabling during a countdown cancels the countdown first.

### The watchdog: restart if it stops

A tray app can be closed by a crash, an installer, or a stray `taskkill`, and
then nothing watches the plug until you sign in again. **Restart if it stops**
installs a per-user scheduled task (`UPSGuard-Watchdog`) that runs
`UPSGuard.exe --watchdog` every five minutes. That mode is part of the same
windowed exe, so the check is completely silent - no console window flashes on
screen - and it starts `UPSGuard.exe --tray` if the real app is not answering.
It needs no elevation and no password, because it runs as you, in your session,
with your rights.

It is deliberately quiet about one case: if you chose **Exit** in the tray, it
leaves the app closed. That choice writes `runtime/exit.requested`, which the
next real start clears, so the watchdog is live again from then on. Its own log
is `%LOCALAPPDATA%\UPSGuard\logs\watchdog.log`, and only real restarts are
written there. (A source checkout without an installed exe falls back to
`watchdog.ps1`.)

### Watching before sign-in

The Run key and the watchdog task both start at logon, so neither can protect
the PC while it sits on the login screen. **Keep watching before sign-in**
closes that gap with one SYSTEM scheduled task, `UPSGuard-Boot`, created by
`elevated-setup.ps1` (one UAC approval):

* At startup it runs `UPSGuard.exe --boot-check`, which starts the long-lived
  `UPSGuard.exe --boot` monitor only when no tray app is signed in. The task
  repeats every five minutes, so it also revives the monitor if it dies before
  anyone logs in.
* The headless monitor polls the same 16 A plug, keeps the same countdown and
  state file, sends the same Telegram alerts and answers the same commands.
  It runs in session 0, where there is no user desktop, so it cannot draw the
  full-screen overlay or play the local beep; those resume when you sign in.
* At sign-in the tray writes `runtime/takeover.request`, waits for the headless
  monitor to exit, then takes over. It never starts a second poller. If the
  handover does not finish in time it leaves the headless monitor in charge
  instead of double-polling.
* Choosing **Exit** still means exit. A deliberate exit is respected for the
  rest of that Windows session; the next boot starts protection again.

The task runs as `SYSTEM` and is given the user's data folder explicitly
(`--data "%LOCALAPPDATA%\UPSGuard"`), because SYSTEM's own `%LOCALAPPDATA%`
points somewhere else.

A normal token cannot read this task (Task Scheduler answers *Access is denied*,
not *cannot find*), so `elevated-setup.ps1` verifies registration and removal
inside the elevated child and records `Boot=ok` / `DelBoot=ok` in
`elevated-setup-result.txt`. Treat a missing result or any `=failed` as a real
error. Installing or removing the task also stops a session-0 monitor left by
an older build, so it cannot keep the exe locked or run a second watcher.

---

## Setup after install

### 1. Point it at your plugs

```powershell
& "$env:LOCALAPPDATA\Programs\UPSGuard\UPSGuard.exe" --discover
```

The scan lists every host on the /24 with port 80/443 open. TP-Link plugs answer
with `Server: SHIP 2.0`; the router's DHCP names identify them (`P110`, `P116M`).

Use the plug that is fed from **raw wall AC** as the sensor - here the 16 A
`P116M`. Never monitor a plug that sits on the UPS output: it stays up during a
blackout, so the outage would never be declared. One sensor is enough; remove
any UPS-powered plug from this list.

Run `UPSGuard.exe --settings` (or right-click the tray icon and choose
**Settings...**) and fill in the Plugs tab. The JSON below is just what those
fields write:

```json
"plug": {
  "host": "192.168.1.3",
  "extra_hosts": [],
  "labels": {
    "d4:d6:df:bf:45:6b": "16A sensor"
  },
  "macs": {
    "192.168.1.3": "d4:d6:df:bf:45:6b"
  },
  "ports": [80, 443],
  "mac": "d4:d6:df:bf:45:6b",
  "ping_enabled": true,
  "timeout_seconds": 1.5
}
```

`labels` is what makes the alerts readable from a phone: `desk=up` beats
`192.168.1.2=up` when you are not at home. `/status` lists both the name and the
address for each plug.

Names are stored against each plug's **MAC**, not its IP, so a router reboot
that hands out a different address keeps the name on the right device. Older
configs with IP-keyed names are migrated the first time the plug is seen.
`macs` is the learned address-to-hardware map; the app fills it in itself.

`mac` (optional) rejects a recycled DHCP lease. DHCP reservations are still a
good idea, but UPSGuard also follows a known plug to its new address before it
declares an outage, so a lease change cannot cause a false shutdown.

Verify:

```powershell
& "$env:LOCALAPPDATA\Programs\UPSGuard\UPSGuard.exe" --check
```

Expect `Verdict: at least one monitored device is ONLINE`. Flip the breaker those
plugs are on: it must report `UNREACHABLE` within a few seconds.

### 2. Telegram alerts

1. Talk to **@BotFather** → `/newbot` → copy the token.
2. Put it in `config.json`:

```json
"channels": {
  "telegram": {
    "enabled": true,
    "bot_token": "123456:ABC...",
    "chat_id": "864105847",
    "owner_id": "",
    "allow_cancel": true
  }
}
```

`chat_id` is both the destination for alerts and the **only account allowed to
command the bot**. `owner_id` optionally allows a second id (e.g. a group chat)
to cancel as well. Everything else is ignored and logged:

```
Ignored a Telegram command from an unauthorised account (chat=555000111 user=555000111)
```

The check fails closed - a missing or unparsable id never gets through - because a
`cancel` here aborts a real shutdown, and any Telegram user who learns the bot's
username can send one. Your numeric id is what @userinfobot reports; it is the
same number as `chat_id` for a private chat.

On startup the listener also discards commands queued while UPSGuard was closed
(Telegram keeps unconfirmed updates for 24 h), so an old "cancel" cannot abort a
countdown that begins after a restart.

3. Send any message to your bot, then ask UPSGuard for your chat id:

```powershell
& "$env:LOCALAPPDATA\Programs\UPSGuard\UPSGuard.exe" --telegram-id
```

4. Paste the id into `chat_id`, then:

```powershell
& "$env:LOCALAPPDATA\Programs\UPSGuard\UPSGuard.exe" --test-notify
```

You should get a message on your phone. During a real outage the message carries
an inline **Cancel shutdown** button; replying `cancel` works too
(`allow_cancel: false` removes both).

### 3. Test the on-screen alert

```powershell
& "$env:LOCALAPPDATA\Programs\UPSGuard\UPSGuard.exe" --test-alert 15
```

Run it while streaming over Moonlight to confirm it is visible above whatever is
on screen, then press **Cancel** to exercise that path.

### 4. Rehearse the whole flow (never powers off)

```powershell
& "$env:LOCALAPPDATA\Programs\UPSGuard\UPSGuard.exe" --simulate-outage
```

Short countdown, dry run, logs every stage.

---

## Remote control from Telegram

The bot is safe by default: only the account(s) you list may talk to it. The
`chat_id` and `owner_id` are always **admins** (they can power the PC off and
change settings). Add extra people under `allowed_users`; list them again under
`admins` if they should have owner rights, otherwise they are **view-only** and
can only use `/status`, `/menu`, `/plugs` and `/help`. Anyone not listed is
ignored and logged.

All of this is editable in **Settings > Alerts > Telegram**: token, chat id,
owner id, add/remove users, and each user's role.

Every command answers with a confirmation ("Done - the timer is now OFF"),
including buttons. Strangers who find the bot are ignored **and** get a single
"not authenticated, this is a private bot" reply per two minutes - no command
they send is ever executed.

| Command | Effect |
| --- | --- |
| `/menu` | Inline button menu with the current timer/delay - no typing needed |
| `/status` | State, per-plug name + address, countdown remaining, timer/DND state, paused/dry run |
| `/plugs` | Every monitored plug with its number, name and current up/down state |
| `/name 1 Desk plug` | Name a plug by its number (or IP, or current name); `/name 1 clear` removes it |
| `/users` | Everyone allowed to use the bot - name, id and role |
| `/last` | How the previous run ended (clean, power loss, shutdown) and this run's uptime |
| `/alert` | Show the full-screen alert now - ideal for checking a Moonlight stream |
| `/dnd [1h\|4h\|always\|off]` | Silence the **loud PC alarm** (Telegram keeps working) |
| `/dnd schedule on\|off` | Enable/disable the quiet-hours schedule |
| `/dnd schedule 22:00-07:00` | Set the quiet-hours window |
| `/timer on\|off` | Automatic shutdown on/off. **Off = outage alerts, PC never powers off.** |
| `/delay [time]` | How long to wait before shutting down (`2m`, `10m`, `1h`) |
| `/pause` / `/resume` | Stop or restart outage monitoring entirely (persistent) |
| `/shutdown [time]` | Power off after a delay - **asks for confirmation first** |
| `/restart [time]` | Reboot after a delay - **asks for confirmation first** |
| `/sleep` | Suspend now - **asks for confirmation first** |
| `/hibernate` | Hibernate now - **asks for confirmation first** |
| `/cancel` | Abort an outage countdown or a scheduled power action |
| `/sessions` | List terminal sessions (console, RDP) with user, state and id |
| `/rdp disconnect` | Close active RDP sessions - apps inside keep running |
| `/rdp fix` | One-step repair: disconnect RDP sessions, then kill misplaced stream helpers |
| `/streamfix` | Kill Sunshine/Vibepollo helpers stuck in a non-console session |
| `/audio` | List playback devices and mark the current default |
| `/audio N` | Make device N the default for Console, Multimedia and Communications |
| `/audio local` / `/audio stream` | Switch to the first real speaker, or back to Steam Streaming Speakers |
| `/help` | A plain-English explanation of every command |

The timer switch and the delay are the same settings the tray menu edits; both
persist, and changing one is visible from the other immediately.

Only critical alerts (power lost, powering down) make a sound on the phone.
Status replies, menus and startup pings are delivered silently.

`time` accepts `90s`, `5m`, `2h` or a bare number of minutes (`10` = 10 min).
Bare `/shutdown` means 5 minutes, `/restart` means 2.

### Alarm DND (the loud PC alarm)

The noise UPSGuard makes during an outage is local, so it has its own
do-not-disturb switch. It never touches Telegram.

* **Quiet hours** - a schedule, e.g. 22:00-07:00 every day or only on weeknights.
  Set it in the tray (**Alarm DND > Quiet hours schedule**), in
  **Settings > Alerts > Alarm DND**, or with `/dnd schedule 22:00-07:00`.
* **A quick mute** - tray **Alarm DND > Silence for 30 min / 1 hour / 4 hours /
  until I turn it back on**, or `/dnd 1h`. It expires on its own, so a forgotten
  mute cannot leave the alarm silent forever.
* `/dnd off` or tray **Alarm back on** returns to normal immediately.

Two modes: **Silent** (no beep, the toast still appears) and **Completely quiet**
(no beep and no toast). The full-screen warning is controlled separately by
**Full-screen alert**, so you can keep the screen while silencing the noise.
"Still beep if the power actually fails" is available if you want DND to quiet
everything except a real outage.

### Plug names

Ids such as `192.168.1.3` say nothing about which plug is which. Name them once:

* **Settings > Plugs > Plug names**, where each configured plug is listed and a
  selected row can be renamed or cleared, or
* send `/name 1 Desk plug` (see `/plugs` for the numbers), or
* `/name 192.168.1.3 Rack` if you prefer addresses.

The name is attached to the plug's **MAC address**, so it stays on that device
after a router reboot changes its IP. The address is shown next to the name, and
UPSGuard learns the new address automatically instead of treating the old one
as a power cut. A name set on an address before the plug has been seen once is
moved to the MAC the first time it answers.

Names are used in `/status`, `/plugs`, tray notifications, logs and the
full-screen warning. `/users` does the same for Telegram accounts: names are
learned from incoming messages and can be refreshed with the GUI's
**Refresh names** button.

Every power command is two-step: the command only *offers* it, and the inline
button carries a single-use token that expires after 2 minutes. The actual power
request is handed to Windows (`shutdown /t`), so it survives UPSGuard exiting or
your session dropping, and `/cancel` (or the on-screen Cancel button) aborts it
with `shutdown /a`.

### Game-streaming hosts: the RDP trap

On a PC that streams games (Sunshine/Vibepollo/Apollo), an **active RDP session
breaks streaming**: per-session helper processes can spawn inside the RDP
session, lose their pipe to the console-side server, and the stream drops.
UPSGuard helps in three ways:

* `/sessions` lists every terminal session (console, RDP, services) with user,
  state and id - read it before assuming the PC is fine.
* `/rdp disconnect` runs `tsdiscon` on every *Active* RDP session. Unlike
  `logoff`, the session and its apps keep running - only the remote connection
  closes. It still asks for confirmation first.
* `/rdp fix` (alias `/rdpfix`, visible in the bot's command menu) is the
  bundled repair: it disconnects active RDP sessions first (so nothing new
  spawns there), then sweeps for misplaced helpers - the right order in a
  single confirmed step.
* `/streamfix` finds `sunshine*helper` processes whose session differs from the
  console session and kills them; they respawn in the right session on the next
  stream. Also two-step.
* With `detection.rdp_session_alerts` (default on), UPSGuard sends one Telegram
  message each time an RDP session connects, so you know to check `/sessions`
  before the stream dies.

### Game-streaming hosts: silent PC after a stream

Steam Remote Play makes its virtual **Steam Streaming Speakers** the default
while a stream runs and normally puts the old device back afterwards. If the
stream is killed or crashes, the virtual sink can stay the default: every sound
then goes to a device only the remote client can hear, and the PC in the room
goes silent. `/audio` fixes that without touching the Windows sound panel:

* `/audio` lists active playback devices with a number, marks the current
  default, and flags virtual (remote) endpoints.
* `/audio 2` makes device 2 the default for **Console, Multimedia and
  Communications** in one step (no admin rights needed).
* `/audio local` picks the first real speaker (Bluetooth speaker, Realtek,
  HDMI...), `/audio stream` switches back to Steam Streaming Speakers.
* If only virtual devices are active, the bot says so and asks you to power the
  Bluetooth speaker back on or plug in headphones instead of pretending the
  switch worked.

The menu has an **Audio output** tile with **Local speaker**, **Steam stream**
and **Refresh** buttons. This is a manual switch - UPSGuard starts no background
audio watcher.

### Shell access: `/run` exec sessions

`/run` opens a password-protected shell session on the bot (no typing needed -
the **Exec** tile in `/menu` does the same thing):

1. Send `/run` or tap the **Exec** button - the bot asks for the **exec
   password** (set in *Settings > Alerts > Telegram > Exec password*, masked
   with a Show toggle; empty disables the feature entirely). A **Cancel**
   button aborts the prompt.
2. Send the password once as a plain message - the session opens for 10
   minutes and every plain-text message after that runs as a shell command
   (`cmd.exe`, 60 s timeout, output capped at ~3.5k chars). Every reply carries
   a **Close session** button.
3. Tap **Close session**, type `lock` (or `/run lock`), or tap the **Exec**
   tile again to close - or just wait: 10 minutes without a command expires
   the session automatically. Every bot message the session produced (prompt,
   confirmations, outputs) is deleted on close/expiry, so the chat ends up
   clean. *Note: Telegram does not let a bot delete messages you sent, so the
   password and command lines themselves stay until you delete them - only
   the bot's replies are wiped.*
4. `/run admin` does the same with the optional **admin exec password**, but
   only while UPSGuard itself runs elevated (service or "Run as
   administrator") - commands then inherit those rights. Empty password =
   disabled, and it refuses politely when UPSGuard is not elevated.

`/menu` is a live dashboard: the button labels show current state (outage
countdown remaining, plug state, timer, delay, DND, read-only, exec session)
and refresh on every tap.

Slash commands keep working inside a session, so `/status` etc. are unaffected.
`/run` is independent of `/readonly` - the password is its own gate.

### Exec read-only mode: `/readonly`

`/readonly on` restricts **`/run` exec sessions only** to read-only shell
commands - a worry-free mode for poking around without risking a stray
`shutdown /s`. Allowed commands are inspection tools (`ipconfig`, `ping`,
`tasklist`, `netstat`, `systeminfo`, `qwinsta`, `whoami`, pipes like
`ipconfig | findstr IPv4`); anything else - writes, redirection (`>`),
chaining (`&`), PowerShell - is refused inside the session. Menu commands
(`/shutdown`, `/timer`, etc.) are **not** affected. `/readonly off` restores
full exec; the `/menu` dashboard shows the state on its **Exec RO** tile.
View-only users can never toggle it.

The bot also registers its command list with Telegram on start, so clients
show a **Menu** button next to the attachment icon listing every command.

### Knowing whether the PC actually went down

A bot running *on* that machine cannot send anything once the machine is off, so
UPSGuard brackets the event:

1. **Right before power-off** (20 s ahead) it sends *"Shutting down now - this PC
   will be unreachable until it boots again"*. That message leaving is the proof
   the shutdown really happened, and it is sent before the network dies.
2. **On the next start** it sends *"UPSGuard is running"* with the hostname, so
   you know it came back - including after an outage shutdown.
3. If the PC was cut abruptly by power loss, the last thing you get is the outage
   alert; no farewell means the UPS died rather than a clean shutdown.

That covers everything UPSGuard starts itself. Shutdowns **Windows** starts - the
Start menu, Windows Update, another app calling `shutdown.exe`, signing out - are
covered by a hidden top-level window that receives `WM_QUERYENDSESSION` a few
seconds before the session ends. It sends the same kind of farewell
(*"Windows is shutting down or restarting now (it was not UPSGuard)"*, or
*"the Windows session is signing out"* for a logoff), so a restart from the Start
menu no longer looks like a mystery disappearance.

The send happens *inside* that window procedure, not on a background thread:
Windows terminates the process as soon as the procedure returns, which is why a
threaded send used to be cut off mid-request and never arrive. It is bounded to
three seconds (a real send takes about one), so it cannot hold the shutdown open,
and a message that still cannot be delivered - dead link, five-second deadline -
is queued on disk and delivered at the next start as *"Late alert: PC is shutting
down"* instead of being lost.

One limit is worth knowing: a suspend reports *"Suspending now"* but is **not**
counted as a clean end, because the machine may never wake. The next start taps a
small marker file (`runtime/last-exit.json`, refreshed every 5 minutes while
running) and adds a line to the startup message:

```
Last exit: clean (shutdown) at 14 Nov 20:57.
```

or, when the marker was never updated,

```
Last exit: no clean shutdown - power loss or crash. Running since 14 Nov 18:02,
last seen alive 20:57.
```

That is the honest answer to "did it go down on its own?", and it survives a
`taskkill` because nothing needs to run to write it - only the absence of a final
write tells the story.

The same record is available on demand as `/last`, which reports how the previous
run ended plus how long this one has been up, and the startup message and
`/status` name the build (`UPSGuard 1.2.1`), so six installs in two days no longer
look alike.

Disable the startup ping with `notify.announce_startup: false`, the farewell with
`notify.announce_shutdown: false`, or the Windows-originated shutdown reports
with `notify.announce_session_end: false`. All three are checkboxes under
**Settings > Alerts**. The local full-screen warning is configurable separately
(`notify.desktop_overlay`, or the tray's **Full-screen alert** item) and never
affects Telegram.

---

## Configuration reference

| Key | Default | Meaning |
| --- | --- | --- |
| `plug.host` | `""` | Primary plug (IP or resolvable hostname). |
| `plug.extra_hosts` | `[]` | Additional mains devices; outage requires all to be down. |
| `plug.labels` | `{}` | Display names keyed by plug MAC (legacy IP keys still work), e.g. `{"60:15:…": "desk"}`. |
| `plug.macs` | learned | Address-to-MAC map maintained automatically; lets a plug keep its name and be found after a DHCP change. |
| `plug.ports` / `ping_enabled` / `timeout_seconds` | `[80,443]` / `true` / `1.5` | Probe method. |
| `plug.mac` | `null` | Expected MAC of the primary plug. |
| `detection.poll_interval_seconds` | `10` | Probe cadence. |
| `detection.failure_threshold` | `3` | Consecutive misses before suspicion. |
| `detection.confirm_recheck_seconds` | `8` | Delay before confirming. |
| `detection.network_down_policy` | `shutdown` | `shutdown` or `ignore` when LAN *and* internet are also gone. |
| `detection.lan_down_grace_seconds` | `120` | How long the whole LAN must stay down before counting down (`0` = instant). |
| `detection.cancel_snooze_seconds` | `300` | Quiet period after a manual Cancel (`0` = re-arm immediately). |
| `detection.partial_alert_seconds` | `600` | Warn once when one plug stays missing but another answers (`0` = off). |
| `detection.rdp_session_alerts` | `true` | Send one Telegram info alert each time an RDP session connects (it can break game streams). |
| `shutdown.mode` | `shutdown` | `shutdown`, `hibernate` or `sleep`. |
| `shutdown.delay_seconds` | `600` | Grace period. |
| `shutdown.final_grace_seconds` | `30` | Time Windows gives apps to close. |
| `shutdown.cancel_on_restore` | `true` | Cancel if the plugs return. |
| `shutdown.force` | `false` | Force-close apps at the end (`/f`). |
| `shutdown.pre_shutdown_commands` | `[]` | Shell commands run before power-off. |
| `notify.desktop_overlay` | `true` | Full-screen topmost alert (independent of Telegram). |
| `notify.announce_startup` | `true` | Send "UPSGuard is running" to your phone on start. |
| `notify.announce_shutdown` | `true` | Send the farewell ~20 s before power-off. |
| `notify.announce_session_end` | `true` | Also report shutdowns, restarts, logoffs and suspends that Windows started. |
| `notify.beep_seconds` / `repeat_every_seconds` | `5` / `180` | Local alarm + reminder cadence. |
| `notify.dnd` | disabled | Local-alarm quiet hours: `enabled`, `start`, `end`, `days`, `mode` (`silent`/`all`), `keep_critical`. |
| `notify.readonly` | `false` | Exec read-only mode: `/run` sessions accept only read-only shell commands. Toggle with `/readonly`; menu commands unaffected. |
| `notify.channels.telegram` | disabled | `bot_token`, `chat_id`, `owner_id`, `allow_cancel`, `allowed_users`, `admins`, `names`, `exec_password`, `exec_admin_password`. |
| `notify.channels.ntfy` | disabled | `server`, `topic`, `priority` (no account needed). |
| `notify.channels.webhook` | disabled | `url`, `format`: `discord` / `slack` / `generic`. |
| `notify.channels.email` | disabled | SMTP host/port/credentials. |
| `notify.retries` / `timeout_seconds` | `3` / `8` | Delivery retries per channel. |
| `dry_run` | `false` | Log actions without powering off. |

Unsent alerts are spooled to `runtime/outbox.jsonl` and retried on the next start
(e.g. when the internet came back).

---

## Command line

```
UPSGuard.exe                 tray app (same as --tray)
UPSGuard.exe --tray          tray app
UPSGuard.exe --settings      open the settings window
UPSGuard.exe --check         probe the plugs once
UPSGuard.exe --discover      scan the LAN for plugs
UPSGuard.exe --status        print saved state + countdown
UPSGuard.exe --cancel        abort a pending shutdown
UPSGuard.exe --disable       stop monitoring (persistent)
UPSGuard.exe --enable        resume monitoring
UPSGuard.exe --timer off     keep alerts, never power off
UPSGuard.exe --timer on      re-arm automatic shutdown
UPSGuard.exe --delay 10m     change the shutdown grace period
UPSGuard.exe --test-alert N  preview the full-screen alert
UPSGuard.exe --test-notify   send a test message to configured channels
UPSGuard.exe --telegram-id   list chat ids seen by the bot
UPSGuard.exe --enable-autosave   turn on editor auto-save
UPSGuard.exe --simulate-outage   rehearse with a short dry-run countdown
```

---

## Saving your work

Windows shutdown sends `WM_QUERYENDSESSION`, so well-behaved apps flush their own
state. Extra layers:

* `UPSGuard.exe --enable-autosave` sets `files.autoSave = afterDelay` (2 s) in
  VS Code / Insiders / Cursor / VSCodium, backing up each settings file.
* Office: *File → Options → Save → Save AutoRecover info every 1 minute*.
* Notepad++: *Settings → Preferences → Backup → session snapshot*.
* `pre_shutdown_commands` for anything app-specific.

`shutdown.mode: "hibernate"` loses nothing at all and resumes exactly where you
left off - worth it if the UPS has the runtime to finish writing `hiberfil.sys`.

---

## Caveats

* **Exclusive-fullscreen games**: Sunshine captures the game's swapchain, so a
  topmost window may not appear in the stream. Use borderless/windowed mode for
  the games you stream - the alert then shows up reliably.
* **Router/ONT power**: keeping the router and the PC on the UPS is the right
  choice - pushes can still leave the house during a blackout, while the wall-fed
  sensor dies and triggers the alert.
* **Fast shutdown**: the plug disappears, so detection is "plug not answering",
  which is also what a WiFi problem looks like. The immediate slow retry and the
  confirmation recheck absorb short dropouts; a sensor with unstable WiFi can
  still cause a false shutdown. A second **wall-powered** plug on another circuit
  is the optional defence - never a UPS-powered one.
* **One sensor**: with only the 16 A plug monitored, keep it on reliable 2.4 GHz
  WiFi (or a DHCP reservation) and avoid switching that socket off.
* **Sleep/hibernate pauses the loop**; deadlines use wall-clock time, so waking
  past the deadline triggers the shutdown immediately.
* **Auto-start after the outage** is a BIOS setting: *Restore on AC Power Loss →
  Power On*. Without it the PC stays off until you press the button.
* Telegram credentials sit in plain text in `config.json`; it is a per-user file
  under `%LOCALAPPDATA%`, readable only by your account by default.

---

## What the installer changes (and what uninstall removes)

This is the complete list of machine-level changes the installer and app make.
Keep it in step with `installer.iss` and `elevated-setup.ps1` when adding a new
task, key or folder.

| Change | Where | Removed by |
| --- | --- | --- |
| Program files | `%LOCALAPPDATA%\Programs\UPSGuard` | Inno uninstall |
| User data: config, logs, runtime state | `%LOCALAPPDATA%\UPSGuard` | Inno uninstall (`[UninstallDelete]`) |
| Run-key value `UPSGuard` | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | `uninsdeletevalue` and `remove-all` |
| `UPSGuard-Boot` task (SYSTEM) | Task Scheduler root, startup + every 5 min | `elevated-setup.ps1 -Mode remove-all` (self-elevates) |
| `UPSGuard-Watchdog` task | Task Scheduler root, per-user, every 5 min | `remove-all` |
| `UPSGuard-AutoStart` task | Task Scheduler root, per-user, at logon | `remove-all` |
| `UPSGuard-StreamFix` task | Task Scheduler root, per-user, on demand | `remove-all` |
| Start-menu and desktop shortcuts | Start menu / desktop | Inno uninstall |
| Uninstall entry | *Settings → Apps* | Inno uninstall |
| Helper result files | `{app}\elevated-setup-result.txt`, `{app}\streamfix-result.txt` | `[UninstallDelete]` |
| Ownership/request files | `%LOCALAPPDATA%\UPSGuard\runtime\*.json`, `*.request`, `last-version.txt` | `remove-all` and data-folder deletion |

Upgrades overwrite the program files in place and keep `%LOCALAPPDATA%\UPSGuard`
(settings and logs). An upgrade stops the app (including the SYSTEM monitor),
clears `runtime\last-exit.json`, then starts the new build as the original user;
the deliberate stop is therefore not reported as a crash on the next start.
Only an uninstall removes the data folder. If the UAC prompt during uninstall is
declined, the uninstaller finishes and then names the
task that could not be removed; nothing fails silently.

To check a machine after an uninstall:

```powershell
powershell -ExecutionPolicy Bypass -File tools\verify_cleanup.ps1
```

It exits 0 only when every task, the Run-key value, both folders and any running
`UPSGuard` process are gone. The verifier is a development aid and is not
installed.

## Files

| File | Purpose |
| --- | --- |
| `app.py` | Entry point for the frozen exe (tray or CLI). |
| `upsguard.py` | State machine + CLI. |
| `trayapp.py` | System tray UI and enable/disable toggle. |
| `quiet.py` | Quiet hours and one-off mutes for the loud local alarm. |
| `telegram_names.py` | Resolve Telegram ids to names via `getChat`. |
| `settings_ui.py` | Native settings window (plugs, shutdown, alerts, Telegram users, logs). |
| `log_ui.py` | Live, colour-coded log viewer embedded in settings and in its own window. |
| `desktop_alert.py` | Full-screen topmost alert with countdown. |
| `notify_channels.py` | Telegram / ntfy / webhook / email delivery + retries. |
| `remote_commands.py` | Owner-only Telegram commands (/status, /shutdown, ...). |
| `probe.py` | TCP/ICMP/ARP probes, multi-device groups, LAN discovery. |
| `actions.py` | Local notifications, power actions, auto-save patching. |
| `autostart.py` | Run-key management. |
| `watchdog.py` | Silent `--watchdog` mode: restarts the tray app if it has gone. |
| `watchdog.ps1` | PowerShell fallback for a source checkout (the installed copy uses `--watchdog`). |
| `bootmode.py` | PID/takeover coordination between the boot monitor and the tray. |
| `bootapp.py` | `--boot-check` policy and the long-lived `--boot` headless monitor. |
| `changelog.py` | Plain-text release notes sent once per new version. |
| `paths.py` | Dev checkout vs installed layout. |
| `build.ps1`, `installer.iss` | PyInstaller build + Inno Setup installer. |
| `tools/` | Icon generator, local webhook receiver, and the test suites. |
