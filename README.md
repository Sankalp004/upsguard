# UPSGuard

UPSGuard watches smart plugs and other mains-powered Wi-Fi devices on a
UPS-backed Windows PC. When mains power is lost it raises a local alarm, sends
Telegram/ntfy/webhook alerts, can shut the PC down gracefully after a
configurable delay, and exposes owner-only Telegram controls for status, power
actions, RDP/stream repair and audio output.

## Branches

- `python` - the shipping Python/tkinter implementation (v1.2.3).
- `csharp-port` - the native C#/.NET port.
- `main` - this project README only; finalised builds land here when ready.

Build, install and command documentation live on the implementation branches.