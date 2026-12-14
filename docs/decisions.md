# Tunnel Switch validation record

## Preview 0.1.0 · 2026-12-14

The Windows x64 build and simulated tests pass. Treat this as a preview until the live client experiments below pass. No VPN state, startup entries, scheduled tasks or installed VPN clients were changed during development checks.

| Check | Result |
| --- | --- |
| Release build | .NET SDK 10.0.405, seven projects, zero warnings or errors |
| Automated tests | 312 passed, zero failed or skipped, including ten simulated round trips and failure, cancellation, rollback and offline startup cases |
| WPF | 12 home states plus settings and first run, dark and light, 96 and 144 DPI. All 56 PNGs exported from the self-contained build matched the test baselines byte for byte |
| Windows probe | Astrill WireGuard active, one Astrill VPN adapter up, both IPv4 half-defaults on that adapter, physical default present and three test targets routed through Astrill. No probe errors. Tailscale service absent |
| Signers | Windows reported valid signatures for the local Astrill app and tapctl. The observed signer names matched the configured publishers |
| Baseline | `tools/probe.ps1` captured active routes, DNS servers and NRPT in the ignored local capture directory. No public IP request was needed |
| Packaging | Self-contained Velopack 1.2.161 build, per-machine MSI, SHA-256 sidecar. No signing certificate configured. No installation or removal attempted |
| Live trial script | `tools/roundtrip.ps1 -WhatIf` exercised the preview path only |

## Implementation decisions

- Use the [Tailscale CLI](https://tailscale.com/docs/reference/tailscale-cli) with a managed tray process by default. Do not change update preferences or authentication. Resolve a typed name to one peer, verify its exit-node capability, and remember its stable ID after success. No LocalAPI or unattended-mode assumption is necessary to run the default plan.
- Probe the current connection before changing it. Use the observed VPN and active exit node for recovery when available. A hard failure in the first shutdown stage stops the plan. Later failures can restore the previous mode. Same-node Tailscale failures clean up to Direct if there is no distinct working node to restore.
- Check all three IPv4 routes, DNS, and the final client state. Public IP is an optional extra check. The app has no IPv6 leak detector, firewall transition guard or independent packet-forwarding test. The home screen's traffic and verification labels refer to the IPv4 checks.
- Use the existing STA dispatcher and WPF render helper with checked-in PNG comparisons instead of adding a separate XAML snapshot framework. A difference above 0.3% of the maximum summed pixel-channel difference writes a received image in the test output and fails the test.
- Use a fixed command surface over a user-specific pipe. Console switches and the tray app use one machine-wide instance guard. The scheduled task targets the real installed executable under Program Files. Leave automatic app updates off. Run the [MSI](https://docs.velopack.io/packaging/installer) manually after quitting the app.

## Live experiments

These experiments need the owner's configured clients, an available exit node, and a maintenance window that allows direct traffic and possible loss of connectivity. The test fixtures contain synthetic tailnet data. A captured status response from a live tailnet still needs sanitizing before it can become a fixture.

| Experiment | Current evidence and remaining check |
| --- | --- |
| E1 · Astrill control | WireGuard was observable. Measure both hotkey directions, lock-screen behavior, and StealthVPN process identity. The app infers transitions from process, adapter and routes. It has no confirmed UI Automation or log signal. |
| E2 · Startup | Verify auto-connect behavior and that the recorded Run entry and Tailscale shortcut are suppressed and restored on this PC. |
| E3 · Adapter | Verify signed tapctl creation, name support, DriverGuid and adapter count in both protocols. Confirm that closing the disconnected Astrill window exits cleanly. A disconnected GUI that stays open can be terminated after the path check. Compare DNS and NRPT captures. |
| E4 · Tailscale lifetime | Verify sign-in persistence, CLI status, online exit node, LAN preference and tray lifetime across service restarts. |
| E5 · Cleanup | Check route, DNS, NRPT and vendor kill-switch state after a stuck disconnect. Helper restart is a fallback. The app does not delete arbitrary DNS rules or firewall filters. |
| E6 · Coexistence | Untested and outside the default plan. The implementation stops Tailscale before preparing Astrill. |
| E7 · Power and login | Verify one reboot per mode, three sleep cycles including mid-switch, offline login, Stay Direct, and service or shortcut recreation during Astrill use. |
| E8 · Elevation | Verify installed task execution from the signed-in non-elevated shell, second-launch focus, uninstall cleanup, and that an untrusted install path cannot be registered. |

## Run the live checks

1. Keep the Astrill installer locally. Configure the Astrill hotkey, Tailscale sign-in and an online exit node. Save settings in the app, then quit it from the tray.
2. From an elevated PowerShell window in the checkout, build Release and start with Astrill connected using the specified protocol.

```powershell
./tools/probe.ps1
./tools/roundtrip.ps1 -Protocol WireGuard -Count 5 -WhatIf
./tools/roundtrip.ps1 -Protocol WireGuard -Count 5
```

3. Change protocol in Astrill, reconnect, then run `./tools/roundtrip.ps1 -Protocol StealthVpn -Count 5`. Use `-Exe` for the installed executable. The script requires confirmation before switching. It stops on a failed switch or baseline mismatch and attempts to return to Astrill after each successful Tailscale leg.
4. Review full captures for unexpected routes and DNS changes. Automated comparisons cover the IPv4 default and half-default routes, populated NIC DNS servers and selected NRPT properties. Host routes, metrics, interface IDs and filter state need separate inspection.
5. Test with an offline exit node and check the actual final egress. Record failure and recovery timings, adapter counts and redacted differences here. Do not commit raw captures.
