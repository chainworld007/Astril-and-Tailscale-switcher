# Tunnel Switch validation record

## Preview 0.1.3 · 2026-12-15

The Release build completed with zero warnings and errors. `dotnet test --solution TunnelSwitch.slnx -c Release` passed all 400 tests across three projects, with zero failures or skips. The unsigned x64 MSI matched its SHA-256 sidecar.

This release adds the installation check (`--check-install [--fix]`, Settings → Installation, and a startup notice). It also fixes two Astrill problems seen in the Dec 14–15 logs. Switching from Astrill to Tailscale failed at "Close Astrill" because the app checked the process list once, just after killing Astrill. Switching to Astrill needed a second hotkey press because Astrill ignored a press sent 3 s after launch. Both fixes passed simulated and unit tests only. Verify them with live switches. The log line "Astrill registered … after N ms" records how long Astrill took.

## Preview 0.1.2 · 2026-12-15

The Release build completed with zero warnings and errors. `dotnet test --solution TunnelSwitch.slnx -c Release` passed all 342 tests across three projects, with zero failures or skips. The packaged app rendered 56 images matching the baselines byte for byte. The unsigned x64 MSI matched its SHA-256 sidecar.

The packaged app's read-only Windows probe found all five destinations routed through Tailscale with no probe errors. It did not request a public IP. Switching, recovery, shutdown and startup were tested with simulated clients. This check did not install the MSI, change any VPN or service settings, or reboot Windows.

| Review finding | Representative regression test |
| --- | --- |
| A missing half-default can go unnoticed | [`A_single_half_default_cannot_verify_astrill_even_when_all_sample_routes_match`](../tests/TunnelSwitch.Windows.Tests/RouteClassifierTests.cs) |
| A partial shutdown can leave the previous VPN disconnected | [`Stage_one_stop_failure_restores_the_exit_node_already_disconnected`](../tests/TunnelSwitch.Core.Tests/SwitchCoordinatorTests.cs) and [`Failure_shows_observed_direct_traffic_and_unknown_when_probes_fail`](../tests/TunnelSwitch.App.Tests/StatusPresenterTests.cs) |
| An uncertain first launch can disconnect the VPNs | [`First_start_does_not_disconnect_on_ambiguous_incomplete_or_offline_detection`](../tests/TunnelSwitch.Core.Tests/StartupReconcilerTests.cs) |
| Quit can interrupt recovery | [`Shutdown_waits_for_an_atomic_step_and_rollback_then_refuses_new_work`](../tests/TunnelSwitch.Core.Tests/SwitchCoordinatorTests.cs) |
| Startup can accept a different or offline exit node | [`Tailscale_restore_only_skips_the_selected_online_exit_node` and `Offline_exit_node_with_tunnel_routes_does_not_skip_restore`](../tests/TunnelSwitch.Core.Tests/StartupReconcilerTests.cs) |
| A changed exit node can escape detection | [`Changed_online_exit_node_offers_reconnection_and_clears_when_restored`](../tests/TunnelSwitch.Core.Tests/WatchdogTests.cs) and [`Same_name_replacement_requires_explicit_reselection`](../tests/TunnelSwitch.Core.Tests/TailscaleStatusParserTests.cs) |
| Switching away can close an unmanaged tray app | [`Unmanaged_tray_survives_switching_away_from_tailscale`](../tests/TunnelSwitch.Core.Tests/SwitchCoordinatorTests.cs) and [`Settings_remove_optional_steps`](../tests/TunnelSwitch.Core.Tests/PlanBuilderTests.cs) |
| Null settings can prevent startup | [`Explicit_null_sections_restore_defaults_without_discarding_privacy_preferences`](../tests/TunnelSwitch.Core.Tests/SettingsStoreTests.cs) |

The [timeline tests](../tests/TunnelSwitch.App.Tests/ActivityTimelineTests.cs) now account for the read-only connection check on rejected requests. The JSON and JSONL traces matched event by event for success (101 events) and recovery (201 events). The [safety tests](../tests/TunnelSwitch.App.Tests/SafetyTests.cs) and [gallery baselines](../tests/TunnelSwitch.App.Tests/Baselines) use the narrower IPv4 wording. When a switch ends without a confirmed connection, `SwitchResult.Final` is now nullable and the displayed result is Unknown.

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
- On first launch, adopt a confirmed mode or wait for the user's choice. Restore a saved Tailscale choice only against its configured device. A replacement with the same name needs explicit selection. The watchdog checks the same ID. Disabling tray management skips launching and closing the Tailscale tray app.
- Probe the current connection before switching and after failures. Attempt recovery if the first shutdown stage disconnected a working VPN before failing. Use the observed VPN and active exit node for recovery when available. Same-node Tailscale failures clean up to Direct if there is no distinct working node to restore. Report an unconfirmed final connection as Unknown. Tray Quit waits for cancellation and recovery to finish.
- Check five destinations across both halves of IPv4, the tunnel's default or paired half-default routes, DNS, and the final client state. Public IP is an optional extra check. The app has no IPv6 leak detector, firewall transition guard or independent packet-forwarding test. The home screen's traffic and verification labels refer to the IPv4 checks.
- Use the existing STA dispatcher and WPF render helper with checked-in PNG comparisons instead of adding a separate XAML snapshot framework. A difference above 0.3% of the maximum summed pixel-channel difference writes a received image in the test output and fails the test.
- Use a fixed command surface over a user-specific pipe. Console switches and the tray app use one machine-wide instance guard. The scheduled task targets the real installed executable under Program Files. Leave automatic app updates off. Run the [MSI](https://docs.velopack.io/packaging/installer) manually after quitting the app.

## Live experiments

These experiments need the owner's configured clients, an available exit node, and a maintenance window that allows direct traffic and possible loss of connectivity. The test fixtures contain synthetic tailnet data. A captured status response from a live tailnet still needs sanitizing before it can become a fixture.

| Experiment | Current evidence and remaining check |
| --- | --- |
| E1 · Astrill control | WireGuard was observable. Astrill registers its toggle with `RegisterHotKey`. In the Dec 14–15 logs it ignored every press sent 3 s after launch, so the app now waits until the hotkey is registered. Measure lock-screen behavior and StealthVPN process identity. The app infers transitions from process, adapter and routes. It has no confirmed UI Automation or log signal. |
| E2 · Startup | Verify auto-connect behavior and that the recorded Run entry and Tailscale shortcut are suppressed and restored on this PC. |
| E3 · Adapter | Verify signed tapctl creation, name support, DriverGuid and adapter count in both protocols. Closing the disconnected Astrill window does not exit the app (Dec 14–15 logs), so the app terminates it after a 2 s grace and the path check. Compare DNS and NRPT captures. |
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
