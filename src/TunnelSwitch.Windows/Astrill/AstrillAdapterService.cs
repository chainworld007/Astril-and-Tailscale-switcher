using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Windows.Processes;
using TunnelSwitch.Windows.Security;

namespace TunnelSwitch.Windows.Astrill;

public sealed record AdapterCandidate(Guid? Id, string Name, string Description, bool Up);

public static partial class AstrillAdapterMatcher
{
    /// <summary>
    /// An adapter is Astrill's when its GUID is the registered DriverGuid, or when it carries Astrill's
    /// adapter name on a Wintun device. A bare ROOT\NET\* device is never enough.
    /// </summary>
    public static bool IsAstrill(AdapterCandidate adapter, string adapterName, Guid? registered)
    {
        if (registered is { } guid && adapter.Id == guid)
        {
            return true;
        }

        var nameMatches = string.Equals(adapter.Name, adapterName, StringComparison.OrdinalIgnoreCase)
            || (adapter.Name.StartsWith(adapterName + " ", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(adapter.Name.AsSpan(adapterName.Length + 1), out var suffix) && suffix > 0);
        return nameMatches && adapter.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase);
    }

    public static AdapterInfo Summarize(IReadOnlyList<AdapterCandidate> all, string adapterName, Guid? registered)
    {
        var matches = all.Where(a => IsAstrill(a, adapterName, registered)).ToArray();
        var primary = matches.FirstOrDefault(a => registered is not null && a.Id == registered)
            ?? matches.FirstOrDefault(a => string.Equals(a.Name, adapterName, StringComparison.OrdinalIgnoreCase))
            ?? matches.FirstOrDefault();

        var status = primary is null ? AdapterStatus.Missing : primary.Up ? AdapterStatus.Up : AdapterStatus.Down;
        return new AdapterInfo(status, primary?.Id, registered, matches.Length, primary?.Name);
    }

    public static Guid? ParseTapctlGuid(string output)
    {
        var match = GuidPattern().Match(output);
        return match.Success && Guid.TryParse(match.Value, out var guid) ? guid : null;
    }

    [GeneratedRegex(@"\{?[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}?")]
    private static partial Regex GuidPattern();
}

public sealed class AstrillAdapterService(
    AstrillLocator locator,
    ISettingsStore settings,
    IProcessRunner runner,
    IExecutableVerifier verifier,
    ILogger<AstrillAdapterService>? logger = null) : IAstrillAdapter
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private string AdapterName => settings.Current.Astrill.Detection.AdapterName;

    public Task<AdapterInfo> ProbeAsync(CancellationToken ct) =>
        Task.Run(() => AstrillAdapterMatcher.Summarize(Candidates(), AdapterName, locator.ReadDriverGuid()), ct);

    public async Task RemoveDuplicatesAsync(CancellationToken ct)
    {
        var registered = locator.ReadDriverGuid();
        var matches = Candidates().Where(a => AstrillAdapterMatcher.IsAstrill(a, AdapterName, registered)).ToArray();
        var keep = matches.FirstOrDefault(a => a.Id == registered)
            ?? matches.FirstOrDefault(a => a.Name.Equals(AdapterName, StringComparison.OrdinalIgnoreCase));
        if (keep == null || matches.Any(a => a != keep && a.Up))
        {
            throw new InvalidOperationException("Check the Astrill adapters in Windows. A duplicate is active or the primary adapter is unclear.");
        }
        foreach (var extra in matches.Where(a => a != keep && a.Id is not null))
        {
            _logger.LogWarning("Deleting duplicate Astrill adapter {Name} {Guid}", extra.Name, extra.Id);
            var result = await RunTapctlAsync(["delete", extra.Id!.Value.ToString("B")], ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException($"tapctl delete failed: {result.Message}");
            }
        }
    }

    public async Task<Guid?> RecreateAsync(CancellationToken ct)
    {
        var result = await RunTapctlAsync(["create", "--hwid", "wintun", "--name", AdapterName], ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"tapctl create failed ({result.ExitCode}): {result.Message}");
        }

        var guid = AstrillAdapterMatcher.ParseTapctlGuid(result.StdOut + "\n" + result.StdErr);
        _logger.LogInformation("tapctl created {Name} {Guid}", AdapterName, guid);
        return guid;
    }

    public Task ApplyGuidFixupAsync(Guid adapterGuid, CancellationToken ct) => Task.Run(() =>
    {
        var previous = locator.ReadDriverGuid();
        locator.WriteDriverGuid(adapterGuid);
        _logger.LogInformation("Astrill DriverGuid {Previous} -> {Current}", previous, adapterGuid);
    }, ct);

    private Task<ProcessResult> RunTapctlAsync(string[] arguments, CancellationToken ct)
    {
        var tapctl = locator.TapctlPath ?? throw new InvalidOperationException("Astrill isn't installed.");
        verifier.EnsureTrusted(tapctl, Publishers.AstrillTools);
        return runner.RunAsync(tapctl, arguments, TimeSpan.FromSeconds(45), ct);
    }

    private static List<AdapterCandidate> Candidates() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Select(n => new AdapterCandidate(
                Guid.TryParse(n.Id, out var id) ? id : null,
                n.Name,
                n.Description,
                n.OperationalStatus == OperationalStatus.Up))
            .ToList();
}
