using System.Net;
using System.Net.Sockets;

namespace TunnelSwitch.Core.Model;

public sealed record TailscalePeer(
    string Id,
    string HostName,
    string DnsName,
    IReadOnlyList<string> TailscaleIps,
    bool Online,
    bool ExitNodeOption,
    bool IsActiveExitNode,
    string Os)
{
    public string DisplayName
    {
        get
        {
            var label = DnsName.Split('.', 2)[0];
            return label.Length > 0 ? label : HostName;
        }
    }

    public string? IPv4 => TailscaleIps.FirstOrDefault(
        ip => IPAddress.TryParse(ip, out var address) && address.AddressFamily == AddressFamily.InterNetwork);
}

public sealed record ExitNodeStatus(string Id, bool Online, IReadOnlyList<string> TailscaleIps);

public sealed record TailscaleStatus(
    TailscaleBackend Backend,
    TailscalePeer? Self,
    IReadOnlyList<TailscalePeer> Peers,
    ExitNodeStatus? ExitNode,
    IReadOnlyList<string> Health)
{
    public TailscalePeer? ActiveExitNodePeer =>
        ExitNode is null
            ? null
            : Peers.FirstOrDefault(p => p.Id == ExitNode.Id) ?? Peers.FirstOrDefault(p => p.IsActiveExitNode);

    public IEnumerable<TailscalePeer> ExitNodeOptions => Peers.Where(p => p.ExitNodeOption);
}
