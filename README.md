# Tunnel Switch

Tunnel Switch is a Windows tray app for switching between Astrill, a Tailscale exit node, and Direct. It uses the Astrill server and protocol already selected in the vendor app. The Windows service and adapter operations require an administrator account.

**Preview release.** The local probe recognized Astrill WireGuard. Real Tailscale switching, adapter recreation, StealthVPN, elevated startup, and reboot recovery still need validation on a configured machine. See [the validation record](docs/decisions.md) before relying on it.

![Astrill connected in the simulated gallery](tests/TunnelSwitch.App.Tests/Baselines/astrill-on.dark.96dpi.png)

## Try the UI safely

Use Windows x64 and the .NET 10 SDK to build from this checkout. Run these commands in PowerShell at the repository root.

```powershell
dotnet build TunnelSwitch.slnx -c Release
$app = '.\src\TunnelSwitch.App\bin\Release\net10.0-windows\TunnelSwitch.exe'
& $app --gallery
& $app --probe --console | Out-Host
```

Gallery mode uses sample data and performs no VPN, startup or service operations. The read-only probe reports current routes and VPN state. It only checks the public IPv4 address if you add `--ip`. On first launch the app adopts a confirmed connection. If the connection is offline, ambiguous or unavailable, it leaves the VPNs alone and waits for you to choose a mode.

## Set up the installed app

1. Keep an Astrill installer available for adapter recovery. Configure **Ctrl+Alt+Shift+A** under **Astrill → Settings → User Interface → Hot Key** or enter the matching shortcut in Tunnel Switch. **Test hotkey** toggles the live VPN.
2. Arrange a maintenance window. Close Astrill before installing or starting Tailscale. Starting the Tailscale service can remove Astrill's Wintun adapter. Sign in through the Tailscale app and make sure another device is [available as an exit node](https://tailscale.com/docs/features/exit-nodes). Tunnel Switch does not manage credentials.
3. Install the self-contained `artifacts\TunnelSwitch-0.1.3-win-x64.msi` under Program Files. The local build is unsigned. The build script generates a SHA-256 file next to it. Use the MSI for elevated startup. Development builds can run manually and cannot register a sign-in task from the checkout.
4. Open Tunnel Switch and choose an exit node or enter its unique device name. After a successful connection the app saves the stable device ID. If you replace that device, select the replacement explicitly even if it has the same name. Optional sign-in startup registers an elevated scheduled task and takes over the VPNs' startup entries. If the task cannot start, launch as administrator and check Settings.
5. Use **Astrill**, **Tailscale**, or **Turn both off**. Direct disconnects the VPNs. Closing the window leaves the app in the tray. Right-click the tray icon for settings, exit-node selection, or Quit. Quitting during a switch requests cancellation and waits for cleanup and recovery.

Switching may briefly expose traffic directly. There is no firewall kill switch. Verification checks five destinations across both halves of IPv4, DNS and an optional public IPv4 lookup through Cloudflare or ipify. A VPN must also have a default route or both half-default routes on the same active tunnel. These checks do not test IPv6 or prove every application is using the tunnel. A failed public-IP lookup alone keeps the tunnel connected.

If a switch fails, the app checks the connection again. By default it attempts to restore a previous VPN that was disconnected, even if the first shutdown stage failed partway through. If the final connection cannot be confirmed, the result is **Unknown**. Check the live route after any failure.

At startup, Tailscale counts as restored only when the selected exit node is online and carrying the IPv4 routes. The watchdog warns if the active node changes. Disabling tray management leaves the Tailscale tray process alone. The app still sets the service to Manual when using it and stops and disables it when switching away. Updates to either VPN may change startup settings or adapter behavior. Use the watchdog warning and Repair to reconcile unexpected changes. Run only one interactive user session with Tunnel Switch on a machine.

## Shortcuts and scripting

| Action | Window shortcut | Optional global shortcut |
| --- | --- | --- |
| Astrill | Ctrl+1 | Ctrl+Alt+1 |
| Tailscale | Ctrl+2 | Ctrl+Alt+2 |
| Direct | Ctrl+0 | Ctrl+Alt+0 |
| Settings | Ctrl+, | |
| Hide | Esc | |

Global shortcuts are off by default. With the tray app running, use its executable to send requests. Pipe output through PowerShell so it waits for the GUI executable.

```powershell
& $app --status | Out-Host
& $app --mode tailscale | Out-Host
& $app --probe --json | ConvertFrom-Json
```

`--mode astrill|tailscale|direct` submits a request to the tray app. Success means the request was accepted. For a synchronous switch, quit the tray app and run `& $app --mode astrill --console | Out-Host` in elevated PowerShell. Check `$LASTEXITCODE`. Code 0 means success, 1 means failure or rejection, 2 indicates invalid arguments, 3 requires elevation and 4 indicates an instance conflict or unavailable pipe.

## Reviewing a switch

After reproducing an issue, use **Details → Export diagnostics** before quitting. The report is saved as `%ProgramData%\TunnelSwitch\diagnostics-*.json`. It includes current state and up to 1,500 structured events from this session. Check `timeline.dropped` for the number of older events omitted. The export excludes addresses, device names, command arguments, command output and exception messages. It retains timestamps, versions, session and switch IDs, settings flags, exception types and error codes. Review it before sharing.

**Details → Open logs** opens `%ProgramData%\TunnelSwitch\logs`. The tray app and standalone console switches write two files automatically. Read-only probes and gallery previews leave these logs alone.

| File | What it contains |
| --- | --- |
| `tunnelswitch-*.log` | Detailed local text with millisecond timestamps, component names, state checks, failure explanations and exception stacks. It can include addresses, device names, paths and other sensitive details. |
| `timeline-*.jsonl` | One structured event per line using the same fields as the export. Use this to investigate earlier sessions or a crash. |

Both files roll daily and again at 10 MiB. The newest 14 files of each type are kept. Manually exported reports remain until you delete them. The Details panel shows the latest 300 messages at Information level and above. Other local users can read the ProgramData folder.

Follow a `switchId` from `SwitchRequested` through `SwitchFinished` or `SwitchBusy`. The `plan` field distinguishes the initial attempt, rollback and Direct fallback. A `StepFinished` event records the action, last phase, verification attempts, timeout flag and total elapsed milliseconds. A skipped action still gets verified. Look for the first failed step before a rollback, then inspect its verification events. A soft failure can leave the switch successful with `verified=false`.

To find the slowest steps in the latest exported switch, run this in PowerShell.

```powershell
$file = Get-ChildItem "$env:ProgramData\TunnelSwitch" -Filter 'diagnostics-*.json' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
$events = (Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json).timeline.events
$last = $events | Where-Object event -eq 'SwitchFinished' | Select-Object -Last 1
$events | Where-Object { $_.switchId -eq $last.switchId -and $_.event -eq 'StepFinished' } |
    Sort-Object elapsedMs -Descending |
    Format-Table plan, stepName, action, outcome, elapsedMs, attempts, timedOut
```

For more network detail, `./tools/probe.ps1` saves Windows routes, DNS and NRPT under the ignored `tools/captures` folder. The capture can contain sensitive network details.

## Upgrades and removal
- Before uninstalling, quit from the tray and run `& $app --uninstall-cleanup | Out-Host` as the original administrator. This removes the logon task and restores backed-up startup entries and the Tailscale service start type. The installer also requests cleanup during removal. Uninstall through Windows Settings. Settings and logs remain under ProgramData. Cleanup does not change which tunnel is connected or rebuild missing adapters.
- Quit after a switch finishes before upgrading. The app does not fetch or automatically apply updates.

### Check the installation

Settings and the startup backup in ProgramData survive upgrades and removal, so an earlier version can leave sign-in startup in a state the new version never revisits. At each start (except first run) the tray app checks for:

| Problem | Fix |
| --- | --- |
| **Start when I sign in** is on but the logon task is missing, starts another or deleted copy, has other arguments, belongs to another account, has no sign-in trigger or is disabled | Registers the task again for this copy |
| The task doesn't let your account start it, so every launch shows a UAC prompt | Registers the task again with the Execute grant |
| Sign-in startup is off but a task still starts the app | Removes the task and restores Astrill's and Tailscale's own startup |
| Astrill's `Run` entry or Tailscale's Startup shortcut came back after a mode was chosen | Moves them aside again and records them for uninstall |
| Tailscale's shortcut is in `suppressed` but `state.json` no longer records it | Records it so uninstall cleanup restores it |
| Temporary `settings.json.tmp` or `state.json.tmp` files older than five minutes | Deletes them |

If something needs attention, a notification appears once per session. Open **Settings → Installation** to see the details and use **Fix problems**. Saving Settings with **Start when I sign in** checked also registers a missing or outdated task again. A copy outside Program Files reports that it can't check sign-in startup and changes nothing.

From an elevated terminal, `& $app --check-install | Out-Host` prints the same report without changing anything. Exit code 0 means no problems and 1 means problems were found. Quit the tray app, then add `--fix` to repair them. The exit code is 0 only when no fixable problems remain. Repairs never connect or disconnect a VPN, rebuild adapters, or start or stop the Tailscale service. Taking back VPN autostart can change the Tailscale service's start type, just as sign-in startup does. The watchdog still reports a running Tailscale service outside Tailscale mode, and you repair it by switching.

## Build, test, package

```powershell
dotnet test --solution TunnelSwitch.slnx -c Release
./tools/package.ps1
```

The xUnit suites use Microsoft.Testing.Platform. They exercise the engine against simulated VPNs, Windows parsing and routing, view models, theme contrast and the WPF gallery at 96 and 144 DPI. Captured baselines live under `tests/TunnelSwitch.App.Tests/Baselines`. For visual review use `& $app --gallery --export artifacts/gallery | Out-Host`. Rendering can vary with Windows fonts and high-contrast settings.

The packaging script installs a repository-local [Velopack tool](https://docs.velopack.io/packaging/installer), publishes the Windows x64 runtime and app together, and writes the per-machine MSI and checksum to `artifacts`. No installation occurs during packaging.

See [the design](docs/doc_plan.md) for the architecture and [validation notes](docs/decisions.md) for the live test procedure and open questions.
