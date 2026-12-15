using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Windows.Network;

public enum InterfaceKind
{
    Physical,
    Astrill,
    Tailscale,
    Loopback,
    OtherTunnel,
}

public sealed record InterfaceInfo(uint Index, string Name, string Description, Guid? Id, InterfaceKind Kind, bool Up);

public sealed record RouteEntry(string Destination, byte PrefixLength, uint InterfaceIndex, uint Metric);

public static class RouteClassifier
{
    public static InterfaceKind ClassifyInterface(
        string name, string description, Guid? id, bool loopback, string astrillName, Guid? astrillGuid)
    {
        if (loopback)
        {
            return InterfaceKind.Loopback;
        }

        if ((astrillGuid is { } guid && id == guid)
            || string.Equals(name, astrillName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(astrillName + " ", StringComparison.OrdinalIgnoreCase))
        {
            return InterfaceKind.Astrill;
        }

        if (description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Tailscale", StringComparison.OrdinalIgnoreCase))
        {
            return InterfaceKind.Tailscale;
        }

        string[] tunnels = ["Wintun", "WireGuard", "TAP-Windows", "OpenVPN"];
        return tunnels.Any(t => description.Contains(t, StringComparison.OrdinalIgnoreCase))
            ? InterfaceKind.OtherTunnel
            : InterfaceKind.Physical;
    }

    public static EgressKind ToEgress(InterfaceKind kind) => kind switch
    {
        InterfaceKind.Astrill => EgressKind.Astrill,
        InterfaceKind.Tailscale => EgressKind.Tailscale,
        InterfaceKind.Loopback => EgressKind.None,
        InterfaceKind.OtherTunnel => EgressKind.Split,
        _ => EgressKind.Physical,
    };

    /// <param name="bestInterfaces">The interface Windows picks for each test address, or null when it has no route.</param>
    public static RouteState Classify(
        IReadOnlyList<(string Target, InterfaceInfo? Interface)> bestInterfaces,
        IReadOnlyList<RouteEntry> routes,
        IReadOnlyDictionary<uint, InterfaceInfo> interfaces)
    {
        var targets = bestInterfaces
            .Select(b => new RouteTarget(
                b.Target,
                b.Interface is null ? EgressKind.None : ToEgress(b.Interface.Kind),
                b.Interface?.Name))
            .ToArray();

        var kinds = targets.Select(t => t.Kind).Where(k => k != EgressKind.None).Distinct().ToArray();
        var egress = kinds.Length switch
        {
            0 => EgressKind.None,
            1 => kinds[0],
            _ => EgressKind.Split,
        };

        // Host routes to the test addresses alone don't establish full IPv4 coverage.
        if (egress is EgressKind.Astrill or EgressKind.Tailscale)
        {
            var tunnel = bestInterfaces.First(b => b.Interface != null && ToEgress(b.Interface.Kind) == egress).Interface!;
            if (!tunnel.Up || bestInterfaces.Any(b => b.Interface != null && b.Interface.Index != tunnel.Index)
                || !CoversBothHalves(routes, tunnel.Index))
            {
                egress = EgressKind.Split;
            }
        }

        var hasPhysicalDefault = routes.Any(r =>
            r.PrefixLength == 0
            && r.Destination == "0.0.0.0"
            && interfaces.TryGetValue(r.InterfaceIndex, out var info)
            && info.Up
            && info.Kind == InterfaceKind.Physical);

        var interfaceName = egress is EgressKind.None or EgressKind.Split
            ? null
            : targets.First(t => t.Kind == egress).InterfaceName;

        return new RouteState(egress, hasPhysicalDefault, interfaceName, targets);
    }

    private static bool CoversBothHalves(IReadOnlyList<RouteEntry> routes, uint index)
    {
        var full = routes.Any(r => r.InterfaceIndex == index && r.PrefixLength == 0 && r.Destination == "0.0.0.0");
        return Covers("0.0.0.0") && Covers("128.0.0.0");

        bool Covers(string network)
        {
            // A /1 on another interface takes precedence over the tunnel's /0.
            var halves = routes.Where(r => r.PrefixLength == 1 && r.Destination == network);
            return halves.Any(r => r.InterfaceIndex == index) || (full && !halves.Any());
        }
    }
}
