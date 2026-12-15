using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using TunnelSwitch.App.Hosting;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Probing;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Core.Tests.Fakes;

namespace TunnelSwitch.App.Tests;

public class ActivityTimelineTests
{
    [Theory]
    [InlineData(true, SwitchOutcome.Succeeded)]
    [InlineData(false, SwitchOutcome.ReturnedToPrevious)]
    public async Task Switch_trace_keeps_all_phases_and_omits_peer_details(bool online, SwitchOutcome expected)
    {
        var dir = Directory.CreateTempSubdirectory("TunnelSwitch-trace-");
        try
        {
            var buffer = new LogBuffer();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSerilog((_, c) => AppHost.ConfigureLogging(c, dir.FullName, buffer));
            var store = new StateStore(VpnMode.Astrill);
            using (var provider = services.BuildServiceProvider())
            {
                var logger = provider.GetRequiredService<ILogger<SwitchCoordinator>>();
                AppHost.LogSession(logger, console: false);
                var machine = new FakeSystem { ExitNodeOnline = online }.InAstrillMode();
                var settings = new SettingsStore(null);
                settings.Save(new AppSettings
                {
                    Tailscale = new TailscaleSettings
                    {
                        ExitNode = new ExitNodeSetting { Id = machine.Peers[0].Id, Name = "private-laptop" },
                    },
                });
                var timings = new SwitchTimings { Scale = 0.05, PollInterval = TimeSpan.FromMilliseconds(40) };
                var plans = new PlanBuilder(machine.Ports, timings, provider.GetRequiredService<ILogger<PlanBuilder>>());
                using var coordinator = new SwitchCoordinator(plans, machine.Ports, store, settings, new StateFile(null),
                    new PublicIpCache(), TimeProvider.System, timings, logger: logger);
                var result = await coordinator.SwitchAsync(VpnMode.Tailscale, SwitchOrigin.Pipe, TestContext.Current.CancellationToken);
                Assert.Equal(expected, result.Outcome);
            }

            var report = Diagnostics.Serialize(store.Current, buffer.Timeline);
            var text = File.ReadAllText(Assert.Single(dir.GetFiles("*.log")).FullName);
            var lines = File.ReadAllLines(Assert.Single(dir.GetFiles("*.jsonl")).FullName);
            using var parsed = JsonDocument.Parse(report);
            var events = parsed.RootElement.GetProperty("timeline").GetProperty("events").EnumerateArray().ToArray();
            Assert.NotEmpty(events);
            Assert.Equal(events.Length, lines.Length);
            for (var i = 0; i < lines.Length; i++)
            {
                using var line = JsonDocument.Parse(lines[i]);
                Assert.True(JsonElement.DeepEquals(line.RootElement, events[i]));
            }
            foreach (var secret in new[] { "private-laptop", "nHomePc1CNTRL", "100.101.102.103", "203.0.113.24" })
                Assert.DoesNotContain(secret, report);

            Assert.Equal("SessionStarted", Kind(events[0]));
            Assert.Equal("SwitchRequested", Kind(events[1]));
            var id = events[1].GetProperty("switchId").GetGuid();
            Assert.Contains(id.ToString(), text);
            Assert.All(events.Skip(1), row =>
            {
                Assert.Equal(id, row.GetProperty("switchId").GetGuid());
                Assert.Equal("Pipe", row.GetProperty("origin").GetString());
                Assert.Equal(events[0].GetProperty("sessionId").GetGuid(), row.GetProperty("sessionId").GetGuid());
            });
            Assert.Contains(events, row => Kind(row) == "BeforeSwitch" && row.GetProperty("effective").GetString() == "Astrill");
            Assert.Contains(events, row => Kind(row) == "AfterPlan");
            Assert.Contains(events, row => Kind(row) == "ApplyFinished");
            Assert.Contains(events, row => Kind(row) == "CheckFinished");
            var steps = events.Where(row => Kind(row) == "StepFinished").ToArray();
            Assert.All(steps, step =>
            {
                Assert.True(step.GetProperty("elapsedMs").GetDouble() >= 0);
                Assert.True(step.GetProperty("stageIndex").GetInt32() > 0);
                Assert.True(step.GetProperty("stepIndex").GetInt32() > 0);
            });
            Assert.Contains(steps, step => step.GetProperty("stepName").GetString() == "Use exit node");
            Assert.Contains(steps, step => step.GetProperty("action").GetString() == "VerifyOnly");
            Assert.Contains(steps, step => step.GetProperty("action").GetString() == "Apply");
            Assert.Equal("SwitchFinished", Kind(events[^1]));
            Assert.Equal(expected.ToString(), events[^1].GetProperty("outcome").GetString());
            if (!online)
            {
                Assert.Contains("private-laptop is offline", text);
                Assert.Equal("Connect to exit node", events[^1].GetProperty("failedStage").GetString());
                Assert.Equal("Warning", events[^1].GetProperty("level").GetString());
                Assert.Contains(steps, step => step.GetProperty("timedOut").GetBoolean() && step.GetProperty("attempts").GetInt32() > 1);
                Assert.Contains(events, row => Kind(row) == "ExitNodeChecked" && !row.GetProperty("exitOnline").GetBoolean());
                Assert.Contains(events, row => Kind(row) == "Recovery");
                Assert.Contains(events, row => Kind(row) == "PlanFinished" && row.GetProperty("plan").GetString() == "Rollback");
            }

            // Keep reproducible examples from simulated machines alongside the test binaries.
            var samples = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "TestResults", "traces"));
            File.WriteAllText(Path.Combine(samples.FullName, $"{expected}.json"), report);
            File.WriteAllText(Path.Combine(samples.FullName, $"{expected}.log"), text);
            File.WriteAllLines(Path.Combine(samples.FullName, $"{expected}.jsonl"), lines);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Busy_and_rejected_requests_are_identifiable_without_starting_a_plan()
    {
        var buffer = new LogBuffer();
        var configuration = new LoggerConfiguration();
        AppHost.ConfigureLogging(configuration, null, buffer);
        using var serilog = configuration.CreateLogger();
        using var factory = LoggerFactory.Create(b => b.AddSerilog(serilog));
        var system = new FakeSystem { TailscaleInstalled = false };
        var store = new StateStore();
        var timings = SwitchTimings.Default;
        using var coordinator = new SwitchCoordinator(new PlanBuilder(system.Ports, timings), system.Ports,
            store, new SettingsStore(null), new StateFile(null), new PublicIpCache(), TimeProvider.System, timings,
            logger: factory.CreateLogger<SwitchCoordinator>());
        var ct = TestContext.Current.CancellationToken;
        using (coordinator.TryBeginMaintenance())
        {
            Assert.Equal(SwitchOutcome.Busy, (await coordinator.SwitchAsync(VpnMode.Direct, ct: ct)).Outcome);
        }
        Assert.Equal(SwitchOutcome.Rejected, (await coordinator.SwitchAsync(VpnMode.Tailscale, ct: ct)).Outcome);

        using var report = JsonDocument.Parse(Diagnostics.Serialize(store.Current, buffer.Timeline));
        var rows = report.RootElement.GetProperty("timeline").GetProperty("events").EnumerateArray().ToArray();
        Assert.Equal(["SwitchRequested", "SwitchBusy", "SwitchRequested", "Preflight", "BeforeSwitch",
            "RouteChecked", "RouteChecked", "RouteChecked", "RouteChecked", "RouteChecked", "SwitchFinished"], rows.Select(Kind));
        Assert.NotEqual(rows[0].GetProperty("switchId").GetGuid(), rows[2].GetProperty("switchId").GetGuid());
        Assert.False(rows[3].GetProperty("accepted").GetBoolean());
        Assert.Equal("Rejected", rows[^1].GetProperty("outcome").GetString());
        Assert.Equal("Direct", rows[^1].GetProperty("final").GetString());
    }

    [Fact]
    public void Report_limits_history_and_excludes_free_text_and_exception_details()
    {
        var timeline = new ActivityTimeline();
        using var logger = new LoggerConfiguration().WriteTo.Sink(timeline).CreateLogger();
        logger.Information("Unstructured secret");
        for (var i = 0; i < 1501; i++)
            logger.Information("{Event} {Attempt} {Detail}", TraceKind.Verification, i, "secret-output");
        logger.Error(new IOException("secret-path"), "{Event} {Peer}", TraceKind.StepError, "secret-peer");

        var report = Diagnostics.Serialize(new StateStore().Current, timeline);
        Assert.DoesNotContain("secret", report);
        using var parsed = JsonDocument.Parse(report);
        var history = parsed.RootElement.GetProperty("timeline");
        Assert.Equal(2, history.GetProperty("dropped").GetInt32());
        var events = history.GetProperty("events");
        Assert.Equal(1500, events.GetArrayLength());
        Assert.Equal(2, events[0].GetProperty("attempt").GetInt32());
        Assert.Equal("IOException", events[1499].GetProperty("exceptionType").GetString());
    }

    private static string? Kind(JsonElement row) => row.GetProperty("event").GetString();
}
