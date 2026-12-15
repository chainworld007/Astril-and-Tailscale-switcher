using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.Tailscale;

namespace TunnelSwitch.Core.Switching;

/// <summary>Builds the four-stage plans from section 4 of the design.</summary>
public sealed class PlanBuilder(SwitchPorts ports, SwitchTimings timings, ILogger<PlanBuilder>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public SwitchPlan Build(VpnMode target, AppSettings settings, Action<PublicIpInfo>? onPublicIp = null) =>
        target switch
        {
            VpnMode.Astrill => new SwitchPlan(target,
            [
                TurnOffTailscale(settings),
                PrepareAstrillAdapter(settings),
                ConnectAstrill(),
                Verify(target, settings, onPublicIp),
            ]),
            VpnMode.Tailscale => new SwitchPlan(target,
            [
                TurnOffAstrill(settings),
                StartTailscale(settings),
                ConnectExitNode(settings),
                Verify(target, settings, onPublicIp),
            ]),
            _ => new SwitchPlan(VpnMode.Direct,
            [
                TurnOffTailscale(settings),
                TurnOffAstrill(settings),
                Verify(VpnMode.Direct, settings, onPublicIp),
            ]),
        };

    private TimeSpan T(double seconds) => timings.Seconds(seconds);

    private SwitchStage TurnOffTailscale(AppSettings settings)
    {
        var service = ports.TailscaleService;
        var client = ports.Tailscale;

        async Task<bool> ServiceStopped(CancellationToken ct) => (await service.QueryAsync(ct)).IsStopped;

        async Task<TailscaleStatus?> StatusIfRunning(CancellationToken ct) =>
            (await service.QueryAsync(ct)).IsRunning ? await client.GetStatusAsync(ct) : null;

        async Task<bool> ExitNodeCleared(CancellationToken ct) =>
            await StatusIfRunning(ct) is not { ExitNode: not null };

        async Task<bool> Disconnected(CancellationToken ct) =>
            await StatusIfRunning(ct) is not { Backend: TailscaleBackend.Running };

        async Task<bool> AutostartBlocked(CancellationToken ct)
        {
            var info = await service.QueryAsync(ct);
            return !info.Installed || (info.StartType == ServiceStartType.Disabled && !info.StartupShortcutPresent);
        }

        var steps = new List<ISwitchStep>
        {
            new DelegateStep("Clear exit node", T(10),
                verify: async ct => StepCheck.From(await ExitNodeCleared(ct), "The exit node is still set."),
                apply: ct => client.SetExitNodeAsync(null, false, ct),
                isSatisfied: ExitNodeCleared,
                severity: StepSeverity.BestEffort),
            new DelegateStep("Disconnect Tailscale", T(5),
                verify: async ct => StepCheck.From(await Disconnected(ct), "Tailscale is still connected."),
                apply: client.DownAsync,
                isSatisfied: Disconnected,
                severity: StepSeverity.BestEffort),
        };
        if (settings.Tailscale.ManageTrayApp)
        {
            steps.Add(new DelegateStep("Close Tailscale app", T(10),
                verify: _ => Task.FromResult(StepCheck.From(!client.IsTrayAppRunning(), "tailscale-ipn.exe is still running.")),
                apply: client.CloseTrayAppAsync,
                isSatisfied: _ => Task.FromResult(!client.IsTrayAppRunning()),
                severity: StepSeverity.BestEffort));
        }
        steps.AddRange([
            new DelegateStep("Stop Tailscale service", T(30),
                verify: async ct => StepCheck.From(await ServiceStopped(ct), "The Tailscale service is still running."),
                apply: service.StopAsync,
                isSatisfied: ServiceStopped),
            new DelegateStep("Keep Tailscale from starting", T(10),
                verify: async ct => StepCheck.From(await AutostartBlocked(ct), "Tailscale can still start on its own."),
                apply: async ct =>
                {
                    await service.SetStartTypeAsync(ServiceStartType.Disabled, ct);
                    await service.SuppressStartupShortcutAsync(ct);
                },
                isSatisfied: AutostartBlocked),
        ]);
        return new SwitchStage("Turn off Tailscale", steps);
    }

    private SwitchStage PrepareAstrillAdapter(AppSettings settings)
    {
        var adapter = ports.Adapter;
        var astrill = ports.Astrill;
        bool NeedsFixup(AdapterInfo info) => settings.Astrill.AdapterFixup == AdapterFixup.Auto
            && info.Guid is not null && info.Guid != info.RegisteredGuid;

        return new SwitchStage("Prepare Astrill adapter",
        [
            new DelegateStep("Restore Astrill adapter", T(60),
                verify: async ct =>
                {
                    var info = await adapter.ProbeAsync(ct);
                    return StepCheck.From(info.Healthy, "Expected exactly one Astrill VPN adapter.");
                },
                apply: async ct =>
                {
                    var info = await adapter.ProbeAsync(ct);
                    if (!info.Healthy && (await astrill.ProbeAsync(ct)).AppRunning)
                        await astrill.ExitAsync(ct);

                    if (info.Count > 1)
                    {
                        await adapter.RemoveDuplicatesAsync(ct);
                        info = await adapter.ProbeAsync(ct);
                    }

                    if (info.Status != AdapterStatus.Missing)
                    {
                        if (info.Healthy && NeedsFixup(info))
                            await adapter.ApplyGuidFixupAsync(info.Guid!.Value, ct);
                        return;
                    }

                    var created = await adapter.RecreateAsync(ct);
                    if (created == null)
                    {
                        var observed = await adapter.ProbeAsync(ct);
                        if (observed.Healthy) created = observed.Guid;
                    }
                    if (settings.Astrill.AdapterFixup == AdapterFixup.Auto
                        && created is { } guid
                        && guid != info.RegisteredGuid)
                    {
                        await adapter.ApplyGuidFixupAsync(guid, ct);
                    }
                },
                isSatisfied: async ct =>
                {
                    var info = await adapter.ProbeAsync(ct);
                    return info.Healthy && !NeedsFixup(info);
                }),
        ]);
    }

    private SwitchStage ConnectAstrill()
    {
        var astrill = ports.Astrill;
        return new SwitchStage("Connect Astrill",
        [
            new DelegateStep("Start Astrill", T(20),
                verify: async ct => StepCheck.From((await astrill.ProbeAsync(ct)).AppRunning, "Astrill didn't start."),
                apply: astrill.LaunchAsync,
                isSatisfied: async ct => (await astrill.ProbeAsync(ct)).AppRunning),
            new AstrillConnectStep(astrill, ports.Adapter, ports.Routes, timings, _logger),
        ]);
    }

    private SwitchStage TurnOffAstrill(AppSettings settings)
    {
        var astrill = ports.Astrill;
        var steps = new List<ISwitchStep> { new AstrillDisconnectStep(astrill, ports.Routes, timings, _logger) };
        if (settings.Astrill.CloseAppInTailscaleMode)
        {
            steps.Add(new DelegateStep("Close Astrill", T(15),
                verify: async ct => StepCheck.From(!(await astrill.ProbeAsync(ct)).AppRunning, "astrill.exe is still running."),
                apply: astrill.ExitAsync,
                isSatisfied: async ct => !(await astrill.ProbeAsync(ct)).AppRunning));
        }

        return new SwitchStage("Turn off Astrill", steps);
    }

    private SwitchStage StartTailscale(AppSettings settings)
    {
        var service = ports.TailscaleService;
        var client = ports.Tailscale;

        async Task<bool> Running(CancellationToken ct) => (await service.QueryAsync(ct)).State == ServiceRunState.Running;

        var steps = new List<ISwitchStep>
        {
            new DelegateStep("Allow Tailscale service to start", T(10),
                verify: async ct => StepCheck.From(
                    (await service.QueryAsync(ct)).StartType == ServiceStartType.Manual,
                    "The Tailscale service isn't set to manual startup."),
                apply: ct => service.SetStartTypeAsync(ServiceStartType.Manual, ct),
                isSatisfied: async ct => (await service.QueryAsync(ct)).StartType == ServiceStartType.Manual),
            new DelegateStep("Start Tailscale service", T(30),
                verify: async ct => StepCheck.From(await Running(ct), "The Tailscale service hasn't started."),
                apply: async ct =>
                {
                    for (var attempt = 1; ; attempt++)
                    {
                        try
                        {
                            await service.StartAsync(ct);
                            return;
                        }
                        catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested)
                        {
                            _logger.LogWarning(ex, "{Event} Tailscale service start after attempt {Attempt}. Waiting {DelayMs} ms",
                                TraceKind.Retry, attempt, T(2).TotalMilliseconds);
                            await Task.Delay(T(2), ct);
                        }
                    }
                },
                isSatisfied: Running),
        };

        if (settings.Tailscale.ManageTrayApp)
        {
            steps.Add(new DelegateStep("Start Tailscale app", T(15),
                verify: _ => Task.FromResult(StepCheck.From(client.IsTrayAppRunning(), "tailscale-ipn.exe didn't start.")),
                apply: client.StartTrayAppAsync,
                isSatisfied: _ => Task.FromResult(client.IsTrayAppRunning())));
        }

        steps.Add(new DelegateStep("Wait for Tailscale", T(30),
            verify: async ct =>
            {
                var status = await client.GetStatusAsync(ct);
                return status.Backend switch
                {
                    TailscaleBackend.NeedsLogin or TailscaleBackend.NeedsMachineAuth => throw new StepFailedException(
                        "Tailscale needs you to sign in. Open Tailscale, sign in, then switch again."),
                    TailscaleBackend.Running or TailscaleBackend.Stopped => StepCheck.Pass,
                    _ => StepCheck.Fail($"Tailscale is {status.Backend}."),
                };
            }));

        return new SwitchStage("Start Tailscale", steps);
    }

    private SwitchStage ConnectExitNode(AppSettings settings)
    {
        var client = ports.Tailscale;
        var exitNode = settings.Tailscale.ExitNode;
        var name = exitNode.Name.Length > 0 ? exitNode.Name : exitNode.Id;

        return new SwitchStage("Connect to exit node",
        [
            new DelegateStep("Bring Tailscale up", T(30),
                verify: async ct => StepCheck.From(
                    (await client.GetStatusAsync(ct)).Backend == TailscaleBackend.Running,
                    "Tailscale isn't connected yet."),
                apply: client.UpAsync,
                isSatisfied: async ct => (await client.GetStatusAsync(ct)).Backend == TailscaleBackend.Running),
            new DelegateStep($"Use exit node {name}", T(10),
                verify: async ct => StepCheck.From(
                    ExitNodeResolver.IsActive(await client.GetStatusAsync(ct), exitNode),
                    $"{name} isn't the active exit node yet."),
                apply: async ct =>
                {
                    var status = await client.GetStatusAsync(ct);
                    var peer = ExitNodeResolver.Resolve(status, exitNode)
                        ?? throw new StepFailedException($"Exit node {name} isn't in your tailnet any more. Pick another one.");
                    if (!peer.ExitNodeOption)
                    {
                        throw new StepFailedException($"{name} no longer offers itself as an exit node.");
                    }

                    var ip = peer.IPv4 ?? throw new StepFailedException($"{name} has no Tailscale IPv4 address.");
                    await client.SetExitNodeAsync(ip, settings.Tailscale.AllowLanAccess, ct);
                }, logTitle: "Use exit node"), // Reapply the LAN preference even if this exit node is already active.
            new DelegateStep("Wait for exit node", T(15),
                verify: async ct =>
                {
                    var status = await client.GetStatusAsync(ct);
                    var matches = ExitNodeResolver.IsActive(status, exitNode);
                    _logger.LogDebug("{Event} backend={Backend}, configured node active={Matches}, online={ExitOnline}",
                        TraceKind.ExitNodeChecked, status.Backend, matches, status.ExitNode?.Online);
                    return StepCheck.From(status.ExitNode?.Online == true && matches,
                        $"Exit node {name} is offline.");
                }),
        ]);
    }

    private SwitchStage Verify(VpnMode target, AppSettings settings, Action<PublicIpInfo>? onPublicIp)
    {
        var expected = target switch
        {
            VpnMode.Astrill => EgressKind.Astrill,
            VpnMode.Tailscale => EgressKind.Tailscale,
            _ => EgressKind.Physical,
        };

        var steps = new List<ISwitchStep>
        {
            new DelegateStep("Flush DNS cache", T(5),
                verify: _ => Task.FromResult(StepCheck.Pass),
                apply: ports.Dns.FlushAsync),
            new DelegateStep("Check routes", T(10),
                verify: async ct =>
                {
                    var route = await ports.Routes.ProbeAsync(ct);
                    _logger.LogRoutes(route);
                    if (route.Egress == expected && route.Targets.Any(t => t.Kind != expected))
                        return StepCheck.Fail("At least one test address has no matching route.");
                    var ok = route.Egress == expected
                        || (target == VpnMode.Direct && route.Egress == EgressKind.None);
                    return StepCheck.From(ok, route.Egress == EgressKind.Split
                        ? "IPv4 routes are split or the tunnel doesn't cover both halves of IPv4."
                        : $"Traffic leaves through {ModeText.Name(route.Egress)}, not {ModeText.Name(expected)}.");
                }),
        };

        if (target != VpnMode.Direct)
        {
            steps.Add(new DelegateStep("Resolve a test name", T(10),
                verify: async ct => StepCheck.From(await ports.Dns.CanResolveAsync(ct), "DNS lookups fail through the tunnel.")));
        }

        if (settings.Switching.VerifyPublicIp)
        {
            steps.Add(new DelegateStep("Check public IP", T(10),
                verify: async ct =>
                {
                    var ip = await ports.PublicIp.ProbeAsync(ct);
                    if (ip is null)
                    {
                        return StepCheck.Fail("The public IP services didn't answer.");
                    }

                    onPublicIp?.Invoke(ip);
                    return StepCheck.Pass;
                },
                severity: StepSeverity.Soft));
        }

        return new SwitchStage("Verify", steps);
    }
}
