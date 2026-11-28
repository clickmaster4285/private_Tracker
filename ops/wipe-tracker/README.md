# Alpha AI Tracker — Full Wipe EXE

Break-glass tool that removes the tracker, DLP service, AppLocker leftovers, hosts/firewall pins, and all data folders.

## Build

```powershell
cd ops\wipe-tracker
dotnet publish -c Release -o publish
```

Output: `publish\AlphaAITracker-FullWipe.exe`

## Run

1. Right-click → **Run as administrator** (UAC prompt).
2. Type `YES` when asked.
3. PC reboots after wipe (use `--no-reboot` to skip).

Silent / no prompt:

```text
AlphaAITracker-FullWipe.exe --yes --no-reboot
```

If AppLocker still blocks this EXE, boot **Safe Mode**, run it there, then reboot normally.
