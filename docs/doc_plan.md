# Tunnel Switch: architecture and implementation plan

- **Status** — Preview implementation available. See [setup and usage](../README.md) and [validation results and remaining experiments](decisions.md). This document records the original design targets. Live switching on this laptop is still unverified.
- **Date:** 2026-12-14 (initial draft 2026-12-13)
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
| Startup ownership | TunnelSwitch owns logon startup for both VPNs | Disabling Astrill `/autostart`, suppressing Tailscale's `StartUp\Tailscale.lnk`, and keeping the `Tailscale` service `Disabled` outside Tailscale mode prevents boot-time collisions |
| Astrill control | Global hotkey (or UI Automation / direct control if Phase 0 finds a cleaner path **(P0)**), with state read from tunnel process, adapter, routes and UI/log state | Astrill has no command line, and a toggle is only safe when intermediate states (`Connecting` / `Disconnecting`) and final state are verified |
| Tailscale control | Windows service (`Disabled` outside Tailscale mode, `Manual` when active) plus `tailscale` CLI / LocalAPI **(P0)**; tray app vs `--unattended` decided in Phase 0 **(P0)** | A CLI-only `tailscale up` on Windows drops when the CLI exits unless a GUI client or unattended mode holds it ([tailscale#7055](https://github.com/tailscale/tailscale/issues/7055)) |
| Source of truth | IPv4 route table (`GetIpForwardTable2`) + multi-target egress probe (`1.1.1.1`, `8.8.8.8`, `9.9.9.9`) + DNS check; IPv4-pinned public IP check as soft verification | Measures real data-plane egress without rolling back a working VPN if public IP endpoints are slow or blocked |
| Failure | Automatic return to the previous VPN on hard failure (stages 2–3 or hard egress/DNS verification); soft public-IP failure degrades to "Connected, not verified" | Never leaves the laptop on a direct connection by surprise, and never aborts a working tunnel over a blocked IP check |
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
     │ service + CLI/IPC    │ hotkey/UIA + tapctl   │ iphlpapi + HTTPS
Tailscale service      Astrill app + helper     Windows network stack
```

- **Elevation:** the exe has an `asInvoker` manifest. Started unelevated, it runs its scheduled task (no UAC prompt) and exits. Because Windows denies unelevated `Run()` on a `Highest` task by default (`ACCESS_DENIED`), task setup applies a custom SDDL granting the signed-in user `Execute` on the task and the task accepts zero user-supplied arguments **(P0)**. On first run only, it relaunches with `runas` (one UAC prompt) to create the task.
- **Scheduled task:** at logon, highest privileges, interactive token, no execution time limit, allowed on battery, priority 4, ignore new instances. Under Velopack's layout (`<installDir>\current\TunnelSwitch.exe` + root stub), the task targets `current\TunnelSwitch.exe` directly so `IgnoreNew` tracks the real process (not the short-lived stub).
- **Single instance & IPC:** a global mutex. A second launch communicates over a named pipe restricted to the signed-in user SID. The pipe accepts only a small typed command enum (`ShowWindow`, `SwitchMode(VpnMode)`, `GetStatus`) — never paths, hotkey strings, or arbitrary settings writes.
- **Unelevated children:** Astrill and (if managed) the Tailscale tray app must run at normal integrity. Because `GetShellWindow()` can be null right after logon while `explorer.exe` initializes, `UserSessionLauncher` waits/retries for Explorer, builds a fresh user environment block (`CreateEnvironmentBlock` + `CREATE_UNICODE_ENVIRONMENT`), and calls `CreateProcessWithTokenW` so children do not inherit the elevated environment. The `explorer.exe "<path>"` fallback is last-resort only (no process handle or reliable CLI arguments).
- **Startup ownership:** TunnelSwitch disables Astrill's `/autostart`, suppresses Tailscale's `%ProgramData%\Microsoft\Windows\Start Menu\Programs\StartUp\Tailscale.lnk`, and keeps the `Tailscale` service `Disabled` outside Tailscale mode so neither client races `StartupReconciler` at boot or logon.
- **Threading & power events:** probes and steps run on background tasks. `SwitchCoordinator` holds a single-entry lock and handles cancellation and `SystemEvents.PowerModeChanged` (pausing/extending switch timeouts across sleep/hibernate). `StateStore` publishes immutable snapshots that view models marshal to the UI thread.

## 3. State model

```csharp
enum VpnMode { Direct, Astrill, Tailscale }                        // what the user chose
enum EffectiveMode { Direct, Astrill, Tailscale, Mixed, Unknown }  // what probes see
enum AstrillProtocol { Unknown, WireGuard, StealthVpn, OpenVpn }
enum TunnelPhase { Disconnected, Connecting, Connected, Disconnecting }

record SystemSnapshot(
    DateTimeOffset At,
    TailscaleState Tailscale,  // Installed, Service, StartType, Backend, Self, ExitNode, ExitNodeOptions, Health, ConnectedSince
    AstrillState Astrill,      // Installed, AppRunning, Protocol, TunnelPhase, Adapter (Missing|Down|Up), AdapterGuid, ConnectedSince
    RouteState Route,          // Egress (Physical|Astrill|Tailscale|Split|None), HasPhysicalDefaultRoute, InterfaceName
    PublicIpInfo? PublicIp);   // Address, Country, CheckedAt

// AppState: Idle(mode, verified) | WaitingForNetwork(desired)
//         | Switching(target, stage, elapsed, canCancel)
//         | Failed(target, stage, reason) | Drift(desired, effective, reason)
```

**ModeClassifier truth table:**

| Astrill tunnel | Tailscale service / exit node | Egress | `EffectiveMode` |
|---|---|---|---|
| Down | Stopped | `Physical` or `None` | `Direct` |
| Connected | Stopped | `Astrill` | `Astrill` |
| Down | Running + exit node active | `Tailscale` | `Tailscale` |
| Down | Running, no exit node (mesh only) | `Physical` | `Direct` (drift if desired ≠ `Direct`, or if service should be off) |
| Connected | Running (any state) | Any | `Mixed` |
| Any | Any | `Split` (targets disagree) or egress disagrees with tunnel state | `Mixed` |
| Probe failed / timed out | — | — | `Unknown` |

| Fact | Probe |
|---|---|
| Tailscale service & start type | `ServiceController("Tailscale")` + SCM `QueryServiceConfig` |
| Tailscale backend, exit node, peers | Tailscale LocalAPI named pipe **(P0)**, falling back to `tailscale status --json` (`BackendState`, `ExitNodeStatus`, `Peer[].ExitNodeOption`). Note: `ExitNodeStatus.Online` reflects control-plane liveness, not data-plane forwarding |
| Astrill tunnel, protocol & uptime | Process `aswgvpnc` (WireGuard) or `asovpnc` (OpenVPN/StealthVPN **(P0)**), its `StartTime` for `ConnectedSince`, plus UIA/log state for intermediate `Connecting`/`Disconnecting` phases **(P0)** |
| Astrill adapter | Wintun device matched by Hardware ID `wintun` plus `DriverGuid` (`HKLM\SOFTWARE\WOW6432Node\Astrill\DriverGuid`) or adapter name `"Astrill VPN"` (never bare `ROOT\NET\*`), plus `NetworkInterface` status |
| Egress & physical connectivity | `GetIpForwardTable2` (`0.0.0.0/0`, `0.0.0.0/1`, `128.0.0.0/1` LUIDs/metrics) + `GetBestInterfaceEx` across `1.1.1.1`, `8.8.8.8` and `9.9.9.9` to detect split routes and whether a physical default route exists |
| Public IP | HTTPS GET forced over IPv4 (`SocketsHttpHandler.ConnectCallback` filtering to `InterNetwork`) on a fresh connection: Cloudflare trace, then ipify |

Local probes poll every 1 s while switching, 5 s with the window open and 15 s in the tray, plus an immediate refresh on `NetworkAddressChanged`. The public IP probe is **never** run on the polling timer — only on switch completion, `NetworkAddressChanged` (debounced), or explicit user refresh.

## 4. Switching engine

Each step implements `CheckAsync` (already satisfied?), `ApplyAsync` and `VerifyAsync`, with a timeout. A plan has four stages, which are the four rows the UI shows.

**To Astrill**

| Stage | Steps | Timeout |
|---|---|---|
| 1. Turn off Tailscale | Clear exit node (`tailscale set --exit-node=`); `tailscale down`; close `tailscale-ipn.exe`; stop service `Tailscale`; set start type to `Disabled` and remove recreated `Tailscale.lnk` if present | 10 s, 5 s, 30 s |
| 2. Prepare Astrill adapter | If the adapter is missing (or duplicated/orphaned): exit `astrill.exe` cleanly **(P0)**, run `tapctl.exe create --hwid wintun --name "Astrill VPN"` **(P0)**, read the new GUID, apply the GUID fix-up if needed **(P0)** | 60 s |
| 3. Connect Astrill | Start `astrill.exe` unelevated if not running and wait for hotkey registration; if not connecting/connected, trigger connect (hotkey or UIA **(P0)**); wait for tunnel process, adapter up and egress on Astrill | 20 s, 45 s |
| 4. Verify | **Hard:** flush DNS cache, verify IPv4 egress on Astrill across all route targets, resolve a test name. **Soft:** check IPv4 public IP (if slow/blocked, save mode and show "Connected, not verified" without rolling back) | 10 s |

**To Tailscale** *(precondition: an exit node must be configured; if empty, open the exit-node picker instead of starting a switch)*

| Stage | Steps | Timeout |
|---|---|---|
| 1. Turn off Astrill | If connected, trigger disconnect and wait for tunnel, routes and NRPT DNS rules to clear (fallback: restart `ASOVPNHelper` **(P0)**); exit `astrill.exe` cleanly (confirming it exits rather than minimizing to tray **(P0)**) | 20 s |
| 2. Start Tailscale | Set service start type `Disabled` → `Manual`; start service with short retry loop (handles cold-boot SCM race on `netprofm`/`WinHttpAutoProxySvc`, [tailscale#22191](https://github.com/tailscale/tailscale/issues/22191)); start tray app unelevated unless `--unattended` suffices **(P0)**; wait for backend; stop with sign-in prompt if `NeedsLogin` | 30 s, 30 s |
| 3. Connect to exit node | `tailscale up --timeout=25s`; resolve exit node's current IP from status JSON by `StableNodeID` (`id`, fallback `name`); `tailscale set --exit-node=<resolved-ip> --exit-node-allow-lan-access=<bool>`; wait for `ExitNodeStatus.Online` | 30 s, 10 s, 15 s |
| 4. Verify | **Hard:** flush DNS cache, verify IPv4 egress on Tailscale across all route targets, resolve a test name (actual data-plane check, since `ExitNodeStatus.Online` only proves control-plane liveness). **Soft:** check IPv4 public IP; save mode | 10 s |

**To Direct** runs stage 1 of both plans.

**Hotkey rules** (the hotkey is a toggle, so a blind press is dangerous):

- Read full state first (process, adapter, and UIA/log phase from E1 **(P0)**) and never press when Astrill is already in the wanted or in-flight (`Connecting`/`Disconnecting`) state.
- Check that the interactive desktop is active (not locked / Secure Desktop / UAC via `OpenInputDesktop` and `SessionSwitch`) before sending input; if locked, defer or fail with a clear reason rather than dropping input silently.
- Wait until no physical modifier key is held and (after a fresh launch) `astrill.exe` has finished initializing, then send Ctrl+Alt+Shift+A with `SendInput`.
- One press per attempt. Only retry once if neither the tunnel process nor an intermediate UIA/log state transition appears within the window (avoiding a destructive double-toggle on a slow handshake).

**Failure, cancellation & sleep policy:**

- **Stage 1 failure:** nothing else has changed; report the error without rollback.
- **Hard failure in stages 2–4** (including hard egress/DNS verification failure): automatically return to the previous VPN (a setting) and show why. When rolling back from Tailscale, always clear `--exit-node=` and stop/disable the service so an offline exit node cannot blackhole traffic.
- **Soft failure in stage 4** (public IP endpoint unreachable/slow): keep the new VPN active, save mode, and display `"Connected, not verified"`.
- **Return also fails:** stay on Direct with a warning and Retry.
- **Cancellation & Quit:** users can cancel an in-progress switch from the footer; cancellation finishes the current atomic step, cleans up, and returns to the previous VPN (or Direct if requested). App Quit/Shutdown waits briefly for atomic step cleanup so services/adapters are not left half-configured.
- **Sleep / Hibernate mid-switch:** `SystemEvents.PowerModeChanged` pauses/extends switch timeouts across suspend/resume instead of rolling back immediately on wake before Wi-Fi reconnects.

**Watchdog** (30 s grace after resume or a network change; offline alerts gated on `Route.HasPhysicalDefaultRoute` so Wi-Fi disconnects show `"No network"` instead of crying wolf):

| Drift | Response |
|---|---|
| Tailscale service running, reset to `Automatic`, or `Tailscale.lnk` recreated outside Tailscale mode (e.g. after a Tailscale update) | Alert; Repair cleans up autostart/service and reruns the Astrill plan |
| Astrill tunnel down in Astrill mode for >30 s while a physical route exists | "Astrill dropped", with Reconnect |
| Exit node offline (or Tailscale connected mesh-only without exit node) in Tailscale mode while online | Alert, with "Back to Astrill" and "Pick another" |
| Both look active or routes are split (`Mixed`) | Alert, with Fix |

**Startup:** wait for a network (up to 60 s). If still offline, enter a quiet `"Waiting for network"` state and reconcile once `NetworkAddressChanged` reports connectivity. When online and effective mode differs from last chosen mode, run the plan after a 5 s cancellable countdown with a one-click `"Stay Direct"` action (for hotel/airport captive portals).

## 5. Storage, logging, security

- **Settings:** `%ProgramData%\TunnelSwitch\settings.json`. Folder creation explicitly applies an ACL (`SYSTEM` and `Administrators` Full Control, `Users` Read-Only, removing default `CREATOR OWNER` write inheritance).
- **State:** `state.json` in the same folder (desired mode, last IP per mode, last switch).
- **Logs** in `logs\` include detailed local text and a structured JSON Lines timeline. Each rolls daily or at 10 MiB with 14 files retained per format. Details shows the latest 300 messages. Diagnostics exports up to 1,500 structured events from the current session. See [Reviewing a switch](../README.md#reviewing-a-switch).
- **Install location:** per-machine under `Program Files` via Velopack MSI (`vpk pack --msi --instLocation PerMachine`, Velopack >= 1.2.158; defaults to `C:\Program Files\<Publisher>\TunnelSwitch\` or custom `VELOPACK_INSTALLDIR`). An elevated task must never point at a user-writable exe; updates via `Update.exe` must never interrupt an active switch or drop elevation on restart.
- **Executable paths & verification:** never read from editable config. Astrill comes from `HKLM\SOFTWARE\WOW6432Node\Astrill\InstallPath`, Tailscale from `%ProgramFiles%\Tailscale`. Before running anything elevated, verify the canonical path is under `Program Files` / `Program Files (x86)` and validate Authenticode via `WinVerifyTrust` with **pinned expected Publisher/Subject** and `WTD_CACHE_ONLY_URL_RETRIEVAL` (avoiding 15–30 s offline CRL/OCSP stalls when switching away from a broken VPN).
- **Named pipe surface:** restricted to the signed-in user SID and limited to a fixed typed command enum (`ShowWindow`, `SwitchMode(VpnMode)`, `GetStatus`), so unelevated same-user processes cannot inject paths, hotkeys, or settings changes.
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
│  ├─ TunnelSwitch.Windows.Tests/  key-code mapping, route classifier
│  └─ TunnelSwitch.App.Tests/      ViewModels, WCAG contrast checks, Verify.Xaml gallery snapshots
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
| xUnit + `Xunit.StaFact` + NSubstitute | Tests (`Xunit.StaFact` runs WPF / `Verify.Xaml` tests on an STA thread) |
| `Verify.Xaml` 5.0 | XAML + PNG snapshot tests for each gallery state, paired with a 96/144 DPI render helper or FlaUI capture with small image-diff tolerance (Phase 3) |
| Velopack (>= 1.2.158) | Per-machine MSI installer (`vpk pack --msi --instLocation PerMachine`) with updates into Program Files (Phase 5) |

## 7. UX design

### Principles

1. The window answers one question first: where is my traffic going right now?
2. The two tiles are mode selectors, like radio buttons. One click switches, with no confirmation dialog.
3. A switch takes 5 to 40 seconds, so progress is shown as named stages with timings, never a bare spinner.
4. "On" is only shown after hard verification; if public IP lookup fails, it says "Connected, not verified".
5. Every error states the cause and offers one primary recovery action.

### Window layout

420 DIP fixed width × 560 DIP default/minimum height (`MinHeight="560"`), custom title bar via `WindowChrome` with `AllowsTransparency="False"` so Windows 11 DWM rounded corners, drop shadow, `DWMWA_BORDER_COLOR`, and ClearType stay intact. Card heights follow the 4-DIP grid below in the default state and expand cleanly for multi-line error/drift banners or Windows Text Scale Factor (>100%); dynamic names (exit-node hostname, country) use `TextTrimming="CharacterEllipsis"` with tooltips. The sketch is not to scale; the table below it has the exact default geometry.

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
| Status card | 24, 52 | 372 × 124 (min) | Radius 12, padding 20. Headline row y 72–100 (dot 10 at x 44, text at x 64); IP row y 108–130; meta row y 140–156 |
| Astrill tile | 24, 192 | 180 × 152 | Radius 12, padding 16 |
| Tailscale tile | 216, 192 | 180 × 152 | 12 gap between tiles |
| Activity card | 24, 360 | 372 × 128 (min) | Four 24-high rows from y 376; icon 16 at x 40; label at x 66; value right-aligned to x 380 |
| Footer | 24, 504 | 372 × 40 | Two text buttons, 32 high ("Turn both off" swaps to "Cancel" while switching; "Stay Direct" during startup countdown) |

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
| Focus ring | `#F2F4F8` | `#14171C` |
| Astrill accent / tint / ink | `#FF8A3D` / `#382A25` / `#1A0F06` | `#C2500C` / `#F9EEE7` / `#FFFFFF` |
| Tailscale accent / tint / ink | `#4C9AFF` / `#1E2C40` / `#06101F` | `#1F6FEB` / `#E9F1FD` / `#FFFFFF` |
| Direct (neutral) | `#8B93A3` | `#5F6878` |
| Success | `#3DD68C` | `#12854F` |
| Warning | `#F5C542` | `#8A5A00` |
| Error | `#FF5C6A` | `#C6283A` |

Dark-theme contrast: primary text on card 15.8:1, secondary 8.1:1, tertiary 4.7:1. Orange on card is 7.4:1 and blue is 6.1:1. Ink on the orange pill is 8.0:1 and on the blue pill 6.7:1. In the light theme, white on the accent fills is 4.7:1 and 4.6:1. The neutral focus ring exceeds 12:1 on Window, Card and both tinted active tiles in both themes without clashing with orange or blue.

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

- **Left click** opens the window above the tray, positioned cleanly across multi-monitor mixed-DPI setups (`SHAppBarMessage` + `MonitorFromPoint` + `GetDpiForMonitor` + work-area clamping); closing the window hides it to the tray.
- **Right-click menu:** Astrill, Tailscale, Turn both off, Exit node (submenu), Open, Settings, Quit — explicitly styled with the app's Dark/Light/High Contrast theme dictionaries (since `H.NotifyIcon.Wpf`'s WPF `ContextMenu` defaults to light chrome).
- **Tooltip:** "Tunnel Switch: Astrill · 203.0.113.24".

### Copy

| State | Headline | Second line |
|---|---|---|
| Astrill on | All traffic goes through Astrill | IP, country, "WireGuard · connected 01:12:45" |
| Tailscale on | All traffic goes through Tailscale | IP, "Exit node home-pc · connected 00:03:10" |
| Connected, not verified | Connected to Astrill (not verified) | "Traffic is routed through Astrill, but public IP check failed." |
| Direct | No VPN. Traffic is direct | "Your real IP" and the address |
| Waiting for network | Waiting for network… | "Will restore Astrill once online." (with "Stay Direct") |
| No network | No network connection | "Reconnect Wi-Fi or Ethernet to check VPN status." |
| Switching | Switching to Tailscale… | Current stage and elapsed time |
| Returned | Couldn't switch to Tailscale | "Exit node home-pc is offline. Went back to Astrill." |
| Drift | Astrill dropped | "Your traffic is direct." with Reconnect |

Notifications use the same wording for completed switches, automatic returns and drift.

### Accessibility

- **Keyboard:** Tab order follows the layout. Ctrl+1, Ctrl+2 and Ctrl+0 switch modes, Esc hides the window, and Ctrl+, opens Settings. Global hotkeys are optional.
- **Focus ring:** 2 px solid `Focus ring` token (`#F2F4F8` dark / `#14171C` light) with a 2 px offset.
- **Screen readers:** each tile has a full name ("Astrill, on"), and the headline is a polite live region.
- **System settings:** a High Contrast dictionary uses system colors.
- **Hit targets:** at least 32 × 32.

### Pixel rules

- **Grid:** card and tile positions, sizes, margins and padding are multiples of 4 DIP, which land on whole pixels at 100, 125, 150, 175 and 200% scaling. Parts inside a row (dots, glyphs, pills, text and the gaps between them) use whole DIPs, and layout rounding snaps them to pixels.
- **Rounding:** `UseLayoutRounding` and `SnapsToDevicePixels` on the root; borders are 1 or 2 px only.
- **Effects:** no effect on any element that contains text. The glow behind an active tile is a separate empty sibling, so text keeps ClearType.
- **Text mode:** `TextFormattingMode="Display"` at 100% scale and `Ideal` above it, updated dynamically in `OnDpiChanged`; the manifest declares PerMonitorV2 DPI awareness.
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

1. Install the .NET 10 SDK; capture a read-only baseline with `tools/probe.ps1` (including `Get-NetRoute`, NIC DNS servers, and `Get-DnsClientNrptRule`).
2. With Astrill off and closed, install Tailscale, sign in, disable Tailscale auto-updates (`tailscale set --auto-update=false`), and test service `Manual` vs `Disabled` and removing `StartUp\Tailscale.lnk`.
3. Run the experiments below and record each outcome in `docs/decisions.md`.

| # | Question | Decides |
|---|---|---|
| E1 | Does the injected hotkey toggle Astrill both ways, and how long does each take? Which tunnel process (and parent process) runs in StealthVPN mode? Do UI Automation (`.tools/flaui-mcp`), window title, tray tooltip or logs expose intermediate `Connecting`/`Disconnecting` state or a direct connect/disconnect action? Does `SendInput` fail while the workstation is locked? | Hotkey vs UIA strategy, timeouts, intermediate state detection, lock-screen handling |
| E2 | Does Astrill connect by itself when launched? Does disabling Astrill's `/autostart` and removing `StartUp\Tailscale.lnk` with `Tailscale` service `Disabled` prevent both apps from racing at login? | Whether stage 3 needs the hotkey; startup ownership |
| E3 | After Tailscale deletes the adapter, does `tapctl create` restore WireGuard and StealthVPN? Does `--name` work, and do repeated runs leave duplicate/orphaned devices? Is an Astrill restart or a `DriverGuid` update needed? How does `astrill.exe` exit cleanly (not minimize to tray), and do routes, NIC DNS and `Get-DnsClientNrptRule` return to baseline? | Adapter fix-up, clean Astrill shutdown, DNS/NRPT cleanup |
| E4 | Without its tray app, does Tailscale stay signed in and connected across service restarts? With `--unattended`? Can status be read directly from Tailscale's Windows LocalAPI named pipe instead of spawning `tailscale.exe`? | Whether to manage the tray app; zero-spawn status polling |
| E5 | Does closing Astrill while connected clean up routes, DNS/NRPT rules and any WFP/Kill Switch filters? | Fallback for a stuck disconnect |
| E6 | With the Tailscale service running but disconnected, can Astrill's adapter be recreated and used? | A faster switch mode later |
| E7 | Reboot once in each mode (including checking cold-boot SCM service start behavior for `Tailscale`) | Startup defaults and retry policy |
| E8 | Can an unelevated `TunnelSwitch.exe` run the `Highest`-privilege scheduled task without UAC when the task has a custom SDDL granting the user `Execute`? | Elevation relaunch design for Phase 4 |

*Done when:* `tools/roundtrip.ps1` completes five round trips in WireGuard and five in StealthVPN with clean route/DNS/NRPT baselines, `E1`–`E8` are recorded in `docs/decisions.md`, and a sample `status --json` is saved as a test fixture.

**Phase 1: skeleton and core**

- Solution, projects, DI host, settings and state stores, logging.
- Snapshot model, `ModeClassifier` (covering the full truth table), `PlanBuilder`, `SwitchCoordinator` (including cancellation and hard/soft verification), failure policy, hotkey parser, Tailscale JSON parser.

*Done when:* unit tests pass for classification, both plans, cancellation, every failure branch and the parsers, all against fakes.

**Phase 2: Windows layer**

- `ProcessRunner`, service control (with `Disabled`/`Manual` toggling and cold-boot retry), Tailscale client (LocalAPI or CLI with `--timeout` and ID-based exit-node resolution), route (`GetIpForwardTable2` + multi-target `GetBestInterfaceEx`) and IPv4-pinned IP probes, adapter service (Hardware ID `wintun` + `DriverGuid`), hotkey/UIA controller with lock-screen detection, unelevated launcher (Explorer wait + `CreateEnvironmentBlock`), Astrill controller, Authenticode verification (`WTD_CACHE_ONLY_URL_RETRIEVAL` + pinned publisher).
- A console mode: `TunnelSwitch.exe --mode astrill|tailscale|direct --console`.

*Done when:* ten consecutive console round trips succeed and each forced failure returns to the previous VPN without blackholing traffic.

**Phase 3: UI**

- Theme tokens (dark, light, high contrast, including focus ring), type styles, controls: mode tile, status card, stage list, pill, spinner, text button, styled tray `ContextMenu`.
- `WindowChrome` (`AllowsTransparency="False"`), home page, settings page, first-run setup with a "Test hotkey" button.
- An unelevated `--gallery` dev mode showing every state from design-time data so `.tools/flaui-mcp` and `.tools/snoop` can inspect the UI without running elevated (avoiding UIPI blocks).
- `TunnelSwitch.App.Tests` using `Xunit.StaFact` for ViewModels, WCAG contrast checks, and `Verify.Xaml` snapshots.

*Done when:* WCAG contrast tests pass, and every gallery state matches section 7 in screenshots at 96 DPI (100%) and 144 DPI (150%) via a custom DPI render helper or FlaUI capture with small diff tolerance, committed as `Verify.Xaml` baselines.

**Phase 4: shell integration**

- Runtime tray icon renderer, multi-monitor mixed-DPI popup positioning, themed tray menu, notifications, single instance (typed named pipe), scheduled task install/removal (with custom SDDL from E8 and targeting `current\TunnelSwitch.exe`), startup autostart suppression, restore at login (with offline wait and "Stay Direct" countdown), exit-node picker, optional global hotkeys.

*Done when:* a reboot restores the last mode without a UAC prompt in both modes, and launching unelevated focuses or starts the elevated instance with zero UAC prompts.

**Phase 5: hardening**

- Watchdog (gated on physical connectivity) and drift screens, `PowerModeChanged` sleep/resume mid-switch handling, network-change handling, diagnostics export, command-line verbs for scripting (via the restricted named pipe), per-machine Velopack MSI installer and uninstaller (`vpk pack --msi --instLocation PerMachine`, ensuring updates do not interrupt active switches or drop elevation).

*Done when:* a soak test passes: three reboots, three sleep cycles (including sleep mid-switch), twenty switches, an offline startup, and a simulated Tailscale service start / `Tailscale.lnk` recreation during Astrill mode.

**Phase 6: optional**

- Transition guard: block direct traffic during a switch with firewall filters that Windows removes automatically if the app dies.
- Faster switching if E6 passes.
- Event stream from Tailscale instead of polling.
- IPv6 leak check (explicit dual-stack probe alongside the IPv4-pinned check).

## 10. Risks

| Risk | Mitigation |
|---|---|
| WireGuard mode does not recover after the adapter is recreated | GUID fix-up from E3; StealthVPN as the safe mode; Astrill installer kept as fallback |
| Hotkey toggle gets out of step, double-toggles on slow handshake, or drops on Secure Desktop / lock screen | UIA/log intermediate state probe from E1; `OpenInputDesktop` lock check; state-verified presses with at most one retry; setup test |
| Tailscale update starts its service, resets start type to `Automatic`, or recreates `Tailscale.lnk` during Astrill mode | Disable Tailscale auto-updates; set service to `Disabled` outside Tailscale mode; watchdog alert and one-click repair |
| Exit node turns out to be offline (or blackholes traffic) after Astrill is already off | Automatic return to Astrill; rollback always clears `--exit-node=` and stops/disables `Tailscale` |
| Public IP endpoint is slow, blocked, or rate-limited on censored networks | Hard vs soft verification split (degrade to `"Connected, not verified"` without rollback); never call IP endpoints on polling timers |
| IPv6 traffic bypasses an IPv4-only VPN during verification | Force IPv4 on `PublicIpProbe`'s `SocketsHttpHandler`; add explicit IPv6 leak check in Phase 6 |
| Unelevated launch cannot trigger `Highest` scheduled task (`ACCESS_DENIED`) | Validate custom task SDDL in E8 before building Phase 4 |
| Offline CRL/OCSP checks stall elevated binary verification (`WinVerifyTrust`) | Pin expected Publisher/Subject and use `WTD_CACHE_ONLY_URL_RETRIEVAL` |
| A few seconds of direct traffic during each switch | Stated in the UI; optional transition guard in Phase 6 |
| An Astrill update changes process names or adapter handling | Detection values in settings; diagnostics export |
