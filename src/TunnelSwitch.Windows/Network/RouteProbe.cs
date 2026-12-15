using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Windows.Astrill;
using Windows.Win32;
using Windows.Win32.NetworkManagement.IpHelper;
using Windows.Win32.Networking.WinSock;

namespace TunnelSwitch.Windows.Network;

/// <summary>Reads the IPv4 route table and asks Windows which interface each test address would use.</summary>
public sealed class RouteProbe(AstrillLocator locator, ISettingsStore settings) : IRouteProbe
{
    // Sample both /1s. These are local route lookups, not packets sent to the targets.
    public static IReadOnlyList<string> Targets { get; } = ["1.1.1.1", "8.8.8.8", "9.9.9.9", "149.112.112.112", "208.67.222.222"];

    public Task<RouteState> ProbeAsync(CancellationToken ct) => Task.Run(Probe, ct);

    public RouteState Probe()
    {
        var interfaces = ReadInterfaces(settings.Current.Astrill.Detection.AdapterName, locator.ReadDriverGuid());
        var routes = ReadIpv4Routes();
        var best = Targets
            .Select(t => (t, BestInterface(t) is { } index && interfaces.TryGetValue(index, out var info) ? info : null))
            .ToArray();
        return RouteClassifier.Classify(best, routes, interfaces);
    }

    public IReadOnlyList<RouteEntry> DefaultRoutes() =>
        ReadIpv4Routes().Where(r => r.PrefixLength <= 1).ToArray();

    private static Dictionary<uint, InterfaceInfo> ReadInterfaces(string astrillName, Guid? astrillGuid)
    {
        var map = new Dictionary<uint, InterfaceInfo>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            int index;
            try
            {
                var ipv4 = adapter.GetIPProperties().GetIPv4Properties();
                if (ipv4 is null)
                {
                    continue;
                }

                index = ipv4.Index;
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            var id = Guid.TryParse(adapter.Id, out var guid) ? guid : (Guid?)null;
            var kind = RouteClassifier.ClassifyInterface(adapter.Name, adapter.Description, id,
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback, astrillName, astrillGuid);
            map[(uint)index] = new InterfaceInfo((uint)index, adapter.Name, adapter.Description, id, kind,
                adapter.OperationalStatus == OperationalStatus.Up);
        }

        return map;
    }

    private static uint? BestInterface(string target)
    {
        var address = BitConverter.ToUInt32(IPAddress.Parse(target).GetAddressBytes(), 0);
        return PInvoke.GetBestInterface(address, out var index) == 0 ? index : null;
    }

    private static unsafe List<RouteEntry> ReadIpv4Routes()
    {
        var error = PInvoke.GetIpForwardTable2(ADDRESS_FAMILY.AF_INET, out MIB_IPFORWARD_TABLE2* table);
        if ((uint)error != 0)
        {
            throw new Win32Exception((int)error);
        }

        try
        {
            var rows = table->Table.AsSpan((int)table->NumEntries);
            var routes = new List<RouteEntry>(rows.Length);
            foreach (var row in rows)
            {
                var destination = row.DestinationPrefix.Prefix.Ipv4.sin_addr;
                var raw = *(uint*)&destination;
                routes.Add(new RouteEntry(
                    new IPAddress(raw).ToString(),
                    row.DestinationPrefix.PrefixLength,
                    row.InterfaceIndex,
                    row.Metric));
            }

            return routes;
        }
        finally
        {
            PInvoke.FreeMibTable(table);
        }
    }
}
