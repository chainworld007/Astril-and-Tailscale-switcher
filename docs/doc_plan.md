# Tunnel Switch: architecture and implementation plan

- **Status:** design only. No code exists yet, and the switching sequence has not been tested on this laptop.
- **Date:** 2026-12-13
- **Stack:** C# and WPF on .NET 10 (long-term support until November 2028)
- **Name:** "Tunnel Switch" is a working name.

Items marked **(P0)** are assumptions that Phase 0 tests on the laptop before any UI is built. The contrast ratios in section 7 are hand-calculated with the WCAG formula and will be re-checked by a unit test.

## Background

### Goal

A Windows desktop tool with two buttons. One sends all traffic through Astrill VPN, in StealthVPN or WireGuard mode. The other sends all traffic through Tailscale, using another computer on the tailnet that is already set up as an exit node.

### Why the two cannot simply run together

- Astrill sends traffic through a virtual network adapter that Windows shows as `Astrill VPN`. It is a Wintun adapter created the legacy way, with device ID `ROOT\NET\0000`.
- Every time the Tailscale service starts, the official `wintun.dll` it loads removes legacy Wintun adapters, including Astrill's. Astrill cannot connect until the adapter is put back.
- Tailscale's maintainers say the fix has to come from Astrill ([tailscale#7937](https://github.com/tailscale/tailscale/issues/7937), open since 2023).
- The recovery confirmed in that report is to stop the Tailscale service and run Astrill's own `tapctl.exe create --hwid wintun`. The report covers Astrill's OpenVPN engine; WireGuard mode is unconfirmed.

So the tool never runs both. It makes exactly one VPN active and puts Astrill's adapter back whenever it switches to Astrill.

### What was found on this laptop

Read-only checks on 2026-12-13:

| Item | Finding |
|---|---|
| Astrill | 3.10.0.3073 in `C:\Program Files (x86)\Astrill\`; started at login with `/autostart`; `astrill.exe` runs unelevated (`asInvoker` manifest) |
| Astrill adapter | `Astrill VPN`, "Wintun Userspace Tunnel", device ID `ROOT\NET\0000`; its GUID is stored in `HKLM\SOFTWARE\WOW6432Node\Astrill\DriverGuid` |
| Astrill when connected (WireGuard) | Process `aswgvpnc` running; routes `0.0.0.0/1` and `128.0.0.0/1` on the adapter |
| Astrill helper service | `ASOVPNHelper` ("Astrill OpenVPN Service"), automatic start |
| Astrill control | No documented command line beyond `/autostart`. The global ON/OFF hotkey is the scriptable control; the owner chose Ctrl+Alt+Shift+A |
| `tapctl.exe` | Astrill edition 2022.10.11; needs administrator rights |
| Tailscale | Client not installed; only the browser-extension helper is present |
| Build tools | Node.js 24, Git and winget are installed; the .NET SDK is not |

## 1. Key decisions

| Decision | Choice | Why |
|---|---|---|
| Model | Exactly one VPN active: Astrill, Tailscale, or neither ("Direct") | The only pattern confirmed to survive the adapter conflict |
| Engine | Desired-state pipeline; every step has check, apply, verify | The same code handles switching, restore at login and repair |
| Process | One elevated tray app, started by a scheduled task | Service control, `tapctl.exe` and hotkey injection all need admin rights. Privileged code sits behind one interface so it can be split out later |
| Astrill control | Global hotkey, with state read from the tunnel process, adapter and routes | Astrill has no command line, and a toggle is only safe when the state is verified |
| Tailscale control | Windows service plus `tailscale` CLI, with the official tray app kept running in Tailscale mode **(P0)** | A CLI-only `tailscale up` on Windows drops when the CLI exits unless a GUI client or unattended mode holds it ([tailscale#7055](https://github.com/tailscale/tailscale/issues/7055)) |
| Source of truth | Which adapter carries traffic to `1.1.1.1`, plus a public IP check | Measures the outcome instead of trusting commands |
| Failure | Automatic return to the previous VPN | Never leaves the laptop on a direct connection by surprise |
| UI | Custom WPF styles, no UI framework | Pixel control and few dependencies |
| Stack | C# and WPF on .NET 10 | Lowest memory and startup cost of the options considered (Tauri, Electron) |

**Out of scope:** running both VPNs at once, choosing Astrill's server or protocol, Tailscale sign-in, per-app split tunnelling.

## 2. Runtime architecture

```
Scheduled task (at logon, highest privileges)
        │
        ▼
TunnelSwitch.exe  (elevated, single instance)
┌────────────────────────────────────────────────────────────────┐
│ App      MainWindow · tray icon · notifications · view models  │
│ Core     StateStore · SwitchCoordinator · PlanBuilder ·        │
│          ModeClassifier · Watchdog · StartupReconciler         │
│ Windows  TailscaleClient · ServiceControl · AstrillController ·│
│          AstrillAdapterService · RouteProbe · PublicIpProbe ·  │
│          HotkeySender · UserSessionLauncher · ProcessRunner    │
└────────────────────────────────────────────────────────────────┘
     │ service + CLI        │ hotkey + tapctl       │ iphlpapi + HTTPS
Tailscale service      Astrill app + helper     Windows network stack
```

- **Elevation:** the exe has an `asInvoker` manifest. Started unelevated, it runs its scheduled task (no UAC prompt) and exits. On first run only, it relaunches with `runas` (one UAC prompt) to create the task.
- **Scheduled task:** at logon, highest privileges, interactive token, no execution time limit, allowed on battery, priority 4, ignore new instances.
- **Single instance:** a global mutex. A second launch sends "show window" over a named pipe restricted to the signed-in user.
- **Unelevated children:** Astrill and the Tailscale tray app must run at normal integrity. They are started with Explorer's token (`CreateProcessWithTokenW`), falling back to `explorer.exe "<path>"`.
- **Threading:** probes and steps run on background tasks. `SwitchCoordinator` holds a single-entry lock. `StateStore` publishes immutable snapshots that view models marshal to the UI thread.

## 3. State model

```csharp
enum VpnMode { Direct, Astrill, Tailscale }                        // what the user chose
enum EffectiveMode { Direct, Astrill, Tailscale, Mixed, Unknown }  // what probes see

record SystemSnapshot(
    DateTimeOffset At,
    TailscaleState Tailscale,  // Installed, Service, Backend, Self, ExitNode, ExitNodeOptions, Health
    AstrillState Astrill,      // Installed, AppRunning, Tunnel, Adapter (Missing|Down|Up), AdapterGuid
    RouteState Route,          // Egress (Physical|Astrill|Tailscale), InterfaceName
    PublicIpInfo? PublicIp);   // Address, Country, CheckedAt

// AppState: Idle(mode, verified) | Switching(target, stage, elapsed)
//         | Failed(target, stage, reason) | Drift(desired, effective, reason)
```

| Fact | Probe |
|---|---|
| Tailscale service | `ServiceController("Tailscale")` |
| Tailscale backend, exit node, peers | `tailscale status --json` (`BackendState`, `ExitNodeStatus`, `Peer[].ExitNodeOption`) |
| Astrill tunnel | Process `aswgvpnc` (WireGuard, seen on this laptop) or `asovpnc` (OpenVPN engine, expected for StealthVPN **(P0)**) |
| Astrill adapter | Wintun adapter with PnP ID `ROOT\NET\*`, plus `NetworkInterface` status |
| Egress | `GetBestInterfaceEx(1.1.1.1)` mapped to an adapter |
| Public IP | HTTPS GET on a fresh connection: Cloudflare trace, then ipify |

Polling is every 1 s while switching, 5 s with the window open and 15 s in the tray, plus an immediate refresh on `NetworkAddressChanged`.

## 4. Switching engine

Each step implements `CheckAsync` (already satisfied?), `ApplyAsync` and `VerifyAsync`, with a timeout. A plan has four stages, which are the four rows the UI shows.

**To Astrill**

| Stage | Steps | Timeout |
|---|---|---|
| 1. Turn off Tailscale | `tailscale down`; close the Tailscale tray app; stop service `Tailscale`; ensure start type is Manual | 10 s, 5 s, 30 s |
| 2. Prepare Astrill adapter | If the adapter is missing: close Astrill, run `tapctl.exe create --hwid wintun --name "Astrill VPN"` **(P0)**, read the new GUID, apply the GUID fix-up if needed **(P0)** | 60 s |
| 3. Connect Astrill | Start `astrill.exe` unelevated if not running; if the tunnel is not up, press the hotkey once; wait for tunnel process, adapter up and egress on Astrill | 20 s, 45 s |
| 4. Verify | Flush DNS cache; resolve a test name; check public IP; save mode | 10 s |

**To Tailscale**

| Stage | Steps | Timeout |
|---|---|---|
| 1. Turn off Astrill | If connected, press the hotkey and wait for the tunnel to stop (fallback: restart `ASOVPNHelper`); close `astrill.exe` **(P0)** | 20 s |
| 2. Start Tailscale | Start the service; start the tray app unelevated; wait for the backend; stop with a sign-in prompt if `NeedsLogin` | 30 s, 30 s |
| 3. Connect to exit node | `tailscale up`; `tailscale set --exit-node=<ip> --exit-node-allow-lan-access=<bool>`; wait for `ExitNodeStatus.Online` | 30 s, 10 s, 15 s |
| 4. Verify | Same as above | 10 s |

**To Direct** runs stage 1 of both plans.

**Hotkey rules** (the hotkey is a toggle, so a blind press is dangerous):

- Read the state first and never press when Astrill is already in the wanted state.
- Wait until no physical modifier key is held, then send Ctrl+Alt+Shift+A with `SendInput`.
- One press per attempt. "Received" means the tunnel process appears or disappears within 8 s; at most one retry.

**Failure policy:**

- If stage 1 fails, nothing else has changed and the error is reported.
- If a later stage fails, the app returns to the previous VPN automatically (a setting) and shows why.
- If the return also fails, it stays on Direct with a warning and Retry.

**Watchdog** (30 s grace after resume or a network change):

| Drift | Response |
|---|---|
| Tailscale service running outside Tailscale mode, for example after a Tailscale update | Alert; Repair reruns the Astrill plan |
| Astrill tunnel down in Astrill mode for more than 30 s | "Astrill dropped", with Reconnect |
| Exit node offline in Tailscale mode | Alert, with "Back to Astrill" and "Pick another" |
| Both look active | Alert, with Fix |

**Startup:** wait for a network (up to 60 s), probe, and if the effective mode differs from the last chosen mode, run the plan after a 5 s cancellable countdown.

## 5. Storage, logging, security

- **Settings:** `%ProgramData%\TunnelSwitch\settings.json`, writable by administrators only.
- **State:** `state.json` in the same folder (desired mode, last IP per mode, last switch).
- **Logs:** `logs\` in the same folder, rolling daily, kept 14 days, plus an in-memory buffer for the Details view.
- **Install location:** `C:\Program Files\TunnelSwitch\`. An elevated task must not point at a user-writable exe.
- **Executable paths:** never read from editable config. Astrill comes from `HKLM\SOFTWARE\WOW6432Node\Astrill\InstallPath`, Tailscale from `%ProgramFiles%\Tailscale`. The Authenticode signer is checked before anything runs elevated.
- **Secrets:** none stored. Sign-in stays inside Astrill and Tailscale.

```json
{
  "startup":   { "launchAtLogin": true, "restoreMode": "Last" },
  "astrill":   { "hotkey": "Ctrl+Alt+Shift+A", "closeAppInTailscaleMode": true, "adapterFixup": "Auto" },
  "tailscale": { "exitNode": { "id": "", "name": "", "ip": "" }, "allowLanAccess": false, "manageTrayApp": true },
  "switching": { "onFailure": "ReturnToPrevious", "verifyPublicIp": true },
  "watchdog":  { "enabled": true, "autoRepair": false },
  "ui":        { "theme": "System", "notifications": "SwitchesAndErrors" }
}
```

## 6. Solution layout and dependencies

```
TunnelSwitch.sln
├─ src/
│  ├─ TunnelSwitch.Core/      net10.0          domain, engine, interfaces, settings model
│  ├─ TunnelSwitch.Windows/   net10.0-windows  services, processes, adapters, routes, input, task
│  └─ TunnelSwitch.App/       net10.0-windows  WPF: Views, ViewModels, Themes, Tray, Assets
├─ tests/
│  ├─ TunnelSwitch.Core.Tests/     engine, classifier, parsers (with captured fixtures)
│  └─ TunnelSwitch.Windows.Tests/  key-code mapping, route classifier
├─ tools/   probe.ps1, roundtrip.ps1, IconGen/
└─ docs/    doc_plan.md (this document), decisions.md (Phase 0 results)
```

| Package | Use |
|---|---|
| `CommunityToolkit.Mvvm` | View models and commands |
| `Microsoft.Extensions.Hosting` | Dependency injection, lifetime, logging |
| `H.NotifyIcon.Wpf` 2.4.1 | Tray icon; it targets .NET 10 and supports generated icons |
| `Microsoft.Windows.CsWin32` | Generated P/Invoke (`SendInput`, DWM, iphlpapi, service config, tokens) |
| `System.ServiceProcess.ServiceController` | Tailscale service |
| `TaskScheduler` 2.12.2 | Creates and removes the run-at-login scheduled task (Phase 4) |
| `Serilog` + file sink | Logs |
| xUnit + NSubstitute | Tests |
| `Verify.Xaml` 5.0 | Snapshot tests that render each gallery state to an image and fail when it changes (Phase 3) |
| Velopack | Installer with updates, installed per machine into Program Files (Phase 5) |

## 7. UX design

### Principles

1. The window answers one question first: where is my traffic going right now?
2. The two tiles are mode selectors, like radio buttons. One click switches, with no confirmation dialog.
3. A switch takes 5 to 40 seconds, so progress is shown as named stages with timings, never a bare spinner.
4. "On" is only shown after verification; otherwise it says "Connected, not verified".
5. Every error states the cause and offers one primary recovery action.

### Window layout

Fixed 420 × 560 DIP (device-independent pixels; one DIP is one pixel at 100% scale), custom title bar, Windows 11 rounded corners, border color set through DWM. The sketch is not to scale; the table below it has the exact geometry.

```
┌────────────────────────────────────────────┐
│ ▣ Tunnel Switch                 ⚙   –   ✕  │ title bar
│ ┌────────────────────────────────────────┐ │
│ │ ● All traffic goes through Astrill     │ │ status card
│ │ 203.0.113.24  Japan         ✓ Verified │ │
│ │ WireGuard · connected 01:12:45         │ │
│ └────────────────────────────────────────┘ │
│ ┌──────────────────┐ ┌──────────────────┐  │
│ │ ✦           [On] │ │ ⛬          [Off] │  │ mode tiles
│ │ Astrill          │ │ Tailscale        │  │
│ │ WireGuard        │ │ via home-pc ▾    │  │
│ │ Ctrl+1           │ │ Ctrl+2           │  │
│ └──────────────────┘ └──────────────────┘  │
│ ┌────────────────────────────────────────┐ │
│ │ ✓ Tunnel: WireGuard running            │ │ activity card
│ │ ✓ Adapter: Astrill VPN up              │ │
│ │ ✓ Route: all traffic through Astrill   │ │
│ │ ✓ Tailscale service stopped            │ │
│ └────────────────────────────────────────┘ │
│ Turn both off                    Details ▾ │ footer
└────────────────────────────────────────────┘
```

| Region | x, y | Size | Detail |
|---|---|---|---|
| Title bar | 0, 0 | 420 × 48 | Icon 18 at (16, 15); title at x 44; buttons 32 × 32 at x 308, 344, 380, y 8 |
| Status card | 24, 52 | 372 × 124 | Radius 12, padding 20. Headline row y 72–100 (dot 10 at x 44, text at x 64); IP row y 108–130; meta row y 140–156 |
| Astrill tile | 24, 192 | 180 × 152 | Radius 12, padding 16 |
| Tailscale tile | 216, 192 | 180 × 152 | 12 gap between tiles |
| Activity card | 24, 360 | 372 × 128 | Four 24-high rows from y 376; icon 16 at x 40; label at x 66; value right-aligned to x 380 |
| Footer | 24, 504 | 372 × 40 | Two text buttons, 32 high |

Inside a tile, relative to its corner: glyph box 40 × 40 at (16, 16) with radius 10; state pill 22 high at top 25, right 16; name at y 72; sub-label at y 96; shortcut hint at y 120.

The activity card has two faces with identical geometry: four live health checks when idle, and the four stages (spinner, check or cross, with duration) while switching. Settings and first-run setup slide in as pages inside the same window.

### Tile states

| State | Fill | Border | Glyph box | Pill |
|---|---|---|---|---|
| Off | Card | 1 px subtle | Hover fill, accent glyph | "Off", gray |
| Hover | Hover | 1 px strong | Same | Same |
| Switching to | Card | 2 px accent, pulsing | Same | Spinner + "Connecting…" |
| On | Mode tint | 2 px accent | Accent fill, ink glyph | "On", accent fill, ink text |
| Blocked during a switch | 45% opacity | Same | Same | Same |
| Failed | Card | 2 px error | Same | "Failed" |
| Not installed | Card | 1 px subtle | 40% opacity | "Not installed" |

### Color

Astrill is warm orange and Tailscale is cool blue. That pair stays distinguishable under the common forms of color blindness, and it leaves red, yellow and green free for status. Position and text always repeat what color says.

| Token | Dark | Light |
|---|---|---|
| Window | `#0F1115` | `#F5F6F8` |
| Card | `#171A21` | `#FFFFFF` |
| Hover | `#1E222B` | `#F0F2F5` |
| Border subtle / strong | `#262B36` / `#343B49` | `#E3E6EB` / `#CDD2DA` |
| Text primary | `#F2F4F8` | `#14171C` |
| Text secondary | `#A9B1C0` | `#4A5261` |
| Text tertiary | `#7C8597` | `#6B7384` |
| Text disabled | `#565E6E` | `#A0A7B4` |
| Astrill accent / tint / ink | `#FF8A3D` / `#382A25` / `#1A0F06` | `#C2500C` / `#F9EEE7` / `#FFFFFF` |
| Tailscale accent / tint / ink | `#4C9AFF` / `#1E2C40` / `#06101F` | `#1F6FEB` / `#E9F1FD` / `#FFFFFF` |
| Direct (neutral) | `#8B93A3` | `#5F6878` |
| Success | `#3DD68C` | `#12854F` |
| Warning | `#F5C542` | `#8A5A00` |
| Error | `#FF5C6A` | `#C6283A` |

Dark-theme contrast: primary text on card 15.8:1, secondary 8.1:1, tertiary 4.7:1. Orange on card is 7.4:1 and blue is 6.1:1. Ink on the orange pill is 8.0:1 and on the blue pill 6.7:1. In the light theme, white on the accent fills is 4.7:1 and 4.6:1.

Tertiary text falls below 4:1 on a tinted tile, so the shortcut hint on the active tile uses the secondary color (6.4:1 or better).

### Type

| Role | Font | Size / line | Weight |
|---|---|---|---|
| Headline | Segoe UI Variable Display | 20 / 28 | Semibold |
| Tile name | Segoe UI Variable Text | 16 / 22 | Semibold |
| Body, stage labels | Segoe UI Variable Text | 13 / 18 | Regular |
| Buttons | Segoe UI Variable Text | 13 / 18 | Semibold |
| Captions, pills, window title | Segoe UI Variable Small | 12 / 16 | Regular (pills Semibold) |
| IP address | Cascadia Mono | 14 / 22 | Regular |
| Durations, log | Cascadia Mono | 12 / 16 | Regular |

Fallbacks are Segoe UI and Consolas. WPF uses the three named cuts of Segoe UI Variable but not its variable axes ([dotnet/wpf#7758](https://github.com/dotnet/wpf/issues/7758)), so weights are checked on screen in Phase 3. Glyphs come from Segoe Fluent Icons, plus two original vector glyphs: a four-point spark for Astrill and three linked nodes for Tailscale. Neither vendor's logo is copied.

### Motion

- **Durations:** hover 120 ms, pill and border 180 ms, tile state 240 ms, page slide 320 ms, all ease-out.
- **Spinner:** 16 px ring with a 2 px stroke, one turn per second.
- **Switching border:** opacity pulse over 1.6 s.
- **Reduced motion:** all of it is disabled when Windows animations are turned off.

### Tray

- **Left click** opens the window above the tray; closing the window hides it to the tray.
- **Right-click menu:** Astrill, Tailscale, Turn both off, Exit node (submenu), Open, Settings, Quit.
- **Tooltip:** "Tunnel Switch: Astrill · 203.0.113.24".

### Copy

| State | Headline | Second line |
|---|---|---|
| Astrill on | All traffic goes through Astrill | IP, country, "WireGuard · connected 01:12:45" |
| Tailscale on | All traffic goes through Tailscale | IP, "Exit node home-pc · connected 00:03:10" |
| Direct | No VPN. Traffic is direct | "Your real IP" and the address |
| Switching | Switching to Tailscale… | Current stage and elapsed time |
| Returned | Couldn't switch to Tailscale | "Exit node home-pc is offline. Went back to Astrill." |
| Drift | Astrill dropped | "Your traffic is direct." with Reconnect |

Notifications use the same wording for completed switches, automatic returns and drift.

### Accessibility

- **Keyboard:** Tab order follows the layout. Ctrl+1, Ctrl+2 and Ctrl+0 switch modes, Esc hides the window, and Ctrl+, opens Settings. Global hotkeys are optional.
- **Focus ring:** 2 px with a 2 px offset.
- **Screen readers:** each tile has a full name ("Astrill, on"), and the headline is a polite live region.
- **System settings:** a High Contrast dictionary uses system colors.
- **Hit targets:** at least 32 × 32.

### Pixel rules

- **Grid:** card and tile positions, sizes, margins and padding are multiples of 4 DIP, which land on whole pixels at 100, 125, 150, 175 and 200% scaling. Parts inside a row (dots, glyphs, pills, text and the gaps between them) use whole DIPs, and layout rounding snaps them to pixels.
- **Rounding:** `UseLayoutRounding` and `SnapsToDevicePixels` on the root; borders are 1 or 2 px only.
- **Effects:** no effect on any element that contains text. The glow behind an active tile is a separate empty sibling, so text keeps ClearType.
- **Text mode:** `TextFormattingMode="Display"` at 100% scale and `Ideal` above it; the manifest declares PerMonitorV2 DPI awareness.
- **Assets:** vector geometry only; tray icons are rendered at runtime for the exact DPI.

## 8. Icon

**Concept: the junction.** One line rises from the bottom to a pivot and splits into two branches, orange to the left and blue to the right. It says "your traffic takes one of two paths", it reads at 16 px, and each state is a variant of the same drawing.

**Master, 256 × 256:**

- Tile: 224 × 224 at (16, 16), radius 56, vertical gradient `#232936` to `#0F1115`, 8% white top highlight.
- Stem: x 128, y 204 to 148, stroke 20, round caps, `#F2F4F8`.
- Pivot: circle r 18 at (128, 148) in `#F2F4F8`, inner dot r 7 in `#0F1115`.
- Left branch: `M128,148 C128,108 76,112 76,72`, stroke 20, `#FF8A3D`; terminal circle r 18 at (76, 60).
- Right branch: `M128,148 C128,108 180,112 180,72`, stroke 20, `#4C9AFF`; terminal circle r 18 at (180, 60).
- The glyph spans y 42 to 214, centered on 128.

**Small, 16 × 16 (tray, no tile):**

- Stem 2 px wide at x 7–9, y 9–14.
- Pivot circle r 2 at (8, 9).
- Terminals r 2 at (3, 3) and (13, 3), with 2 px branches from the pivot.

| Tray state | Drawing |
|---|---|
| Astrill | Left branch orange, right branch at 35% |
| Tailscale | Right branch blue, left branch at 35% |
| Direct | Both branches at 35%, hollow pivot |
| Switching | Target branch alternates 100% and 35% every 500 ms |
| Needs attention | Red dot at bottom right |

The stem is light on a dark taskbar and dark on a light one. A small `tools/IconGen` project renders the `.ico` (16, 20, 24, 32, 40, 48, 64, 256) from the same geometry, with hand-tuned small, medium and large variants.

## 9. Implementation plan

**Before Phase 0 (owner)**

- The Astrill hotkey is saved as Ctrl+Alt+Shift+A (Settings > User Interface > Hot Key).
- The Astrill installer (`astrill-setup-win.exe`) is kept on disk as a fallback.
- The test runs at a time when a few minutes without VPN is acceptable.

**Phase 0: prove the round trip (no UI)**

1. Install the .NET 10 SDK; capture a read-only baseline with `tools/probe.ps1`.
2. With Astrill off and closed, install Tailscale, sign in, set the service to Manual.
3. Run the experiments below and record each outcome in `docs/decisions.md`.

| # | Question | Decides |
|---|---|---|
| E1 | Does the injected hotkey toggle Astrill both ways, and how long does each take? Which tunnel process runs in StealthVPN mode? | Hotkey strategy, timeouts, tunnel detection |
| E2 | Does Astrill connect by itself when launched? | Whether stage 3 needs the hotkey |
| E3 | After Tailscale deletes the adapter, does `tapctl create` restore WireGuard and StealthVPN? Does `--name` work? Is an Astrill restart or a `DriverGuid` update needed? | Adapter fix-up; whether to close Astrill in Tailscale mode |
| E4 | Without its tray app, does Tailscale stay signed in and connected across service restarts? With `--unattended`? | How the session is kept alive |
| E5 | Does closing Astrill while connected clean up routes and DNS? | Fallback for a stuck disconnect |
| E6 | With the Tailscale service running but disconnected, can Astrill's adapter be recreated and used? | A faster switch mode later |
| E7 | Reboot once in each mode | Startup defaults |

*Done when:* `tools/roundtrip.ps1` completes five round trips in WireGuard and five in StealthVPN, and a sample `status --json` is saved as a test fixture.

**Phase 1: skeleton and core**

- Solution, projects, DI host, settings and state stores, logging.
- Snapshot model, `ModeClassifier`, `PlanBuilder`, `SwitchCoordinator`, failure policy, hotkey parser, Tailscale JSON parser.

*Done when:* unit tests pass for classification, both plans, every failure branch and the parsers, all against fakes.

**Phase 2: Windows layer**

- `ProcessRunner`, service control, Tailscale client, route and IP probes, adapter service, hotkey sender, unelevated launcher, Astrill controller.
- A console mode: `TunnelSwitch.exe --mode astrill|tailscale|direct --console`.

*Done when:* ten consecutive console round trips succeed and each forced failure returns to the previous VPN.

**Phase 3: UI**

- Theme tokens (dark, light, high contrast), type styles, controls: mode tile, status card, stage list, pill, spinner, text button.
- Window chrome, home page, settings page, first-run setup with a "Test hotkey" button.
- A gallery page that shows every state from design-time data.

*Done when:* every gallery state matches section 7 in screenshots at 100% and 150% scaling, and those screenshots are the Verify.Xaml baselines.

**Phase 4: shell integration**

- Runtime tray icon renderer and menu, notifications, single instance, scheduled task install and removal, restore at login, exit-node picker, optional global hotkeys.

*Done when:* a reboot restores the last mode without a UAC prompt, in both modes.

**Phase 5: hardening**

- Watchdog and drift screens, sleep and network-change handling, diagnostics export, command-line verbs for scripting, installer and uninstaller (Velopack).

*Done when:* a soak test passes: three reboots, three sleep cycles, twenty switches, and a simulated Tailscale service start during Astrill mode.

**Phase 6: optional**

- Transition guard: block direct traffic during a switch with firewall filters that Windows removes automatically if the app dies.
- Faster switching if E6 passes.
- Event stream from Tailscale instead of polling.
- IPv6 leak check.

## 10. Risks

| Risk | Mitigation |
|---|---|
| WireGuard mode does not recover after the adapter is recreated | GUID fix-up from E3; StealthVPN as the safe mode; Astrill installer kept as fallback |
| Hotkey toggle gets out of step | State-verified presses, one retry, setup test |
| Tailscale update starts its service during Astrill mode | Watchdog alert and one-click repair |
| Exit node turns out to be offline after Astrill is already off | Automatic return to Astrill |
| A few seconds of direct traffic during each switch | Stated in the UI; optional transition guard in Phase 6 |
| An Astrill update changes process names or adapter handling | Detection values in settings; diagnostics export |
