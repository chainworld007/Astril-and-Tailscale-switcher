using System.Text.Json;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;

namespace TunnelSwitch.Core.Tailscale;

/// <summary>Reads the output of <c>tailscale status --json</c>.</summary>
public static class TailscaleStatusParser
{
    public static TailscaleStatus Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException("tailscale status did not return valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("tailscale status JSON is not an object.");
            }

            var self = root.TryGetProperty("Self", out var selfElement) && selfElement.ValueKind == JsonValueKind.Object
                ? ParsePeer(selfElement)
                : null;

            var peers = new List<TailscalePeer>();
            if (root.TryGetProperty("Peer", out var peerMap) && peerMap.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in peerMap.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Object)
                    {
                        peers.Add(ParsePeer(entry.Value));
                    }
                }
            }

            ExitNodeStatus? exitNode = null;
            if (root.TryGetProperty("ExitNodeStatus", out var exit) && exit.ValueKind == JsonValueKind.Object)
            {
                exitNode = new ExitNodeStatus(
                    GetString(exit, "ID"),
                    GetBool(exit, "Online"),
                    GetStrings(exit, "TailscaleIPs").Select(StripPrefixLength).ToArray());
            }

            return new TailscaleStatus(
                ParseBackend(GetString(root, "BackendState")),
                self,
                peers.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray(),
                exitNode,
                GetStrings(root, "Health"));
        }
    }

    public static TailscaleBackend ParseBackend(string value) => value switch
    {
        "NoState" => TailscaleBackend.NoState,
        "NeedsLogin" => TailscaleBackend.NeedsLogin,
        "NeedsMachineAuth" => TailscaleBackend.NeedsMachineAuth,
        "Stopped" => TailscaleBackend.Stopped,
        "Starting" => TailscaleBackend.Starting,
        "Running" => TailscaleBackend.Running,
        _ => TailscaleBackend.Unknown,
    };

    private static TailscalePeer ParsePeer(JsonElement element) => new(
        GetString(element, "ID"),
        GetString(element, "HostName"),
        GetString(element, "DNSName"),
        GetStrings(element, "TailscaleIPs"),
        GetBool(element, "Online"),
        GetBool(element, "ExitNodeOption"),
        GetBool(element, "ExitNode"),
        GetString(element, "OS"));

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string[] GetStrings(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString() ?? "")
                .ToArray()
            : [];

    private static string StripPrefixLength(string address)
    {
        var slash = address.IndexOf('/');
        return slash < 0 ? address : address[..slash];
    }
}

public static class ExitNodeResolver
{
    /// <summary>Finds the configured exit node by stable node ID, falling back to its name.</summary>
    public static TailscalePeer? Resolve(TailscaleStatus status, ExitNodeSetting setting)
    {
        if (setting.Id.Length > 0)
        {
            var byId = status.Peers.FirstOrDefault(p => p.Id == setting.Id);
            if (byId is not null)
            {
                return byId;
            }
        }

        if (setting.Name.Length == 0)
        {
            return null;
        }

        var matches = status.Peers.Where(p =>
            string.Equals(p.DisplayName, setting.Name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.HostName, setting.Name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.DnsName.TrimEnd('.'), setting.Name.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public static bool IsActive(TailscaleStatus status, ExitNodeSetting setting)
    {
        if (status.ExitNode is not { } active)
        {
            return false;
        }

        return (setting.Id.Length > 0 && active.Id == setting.Id) || Resolve(status, setting)?.Id == active.Id;
    }

    public static ExitNodeSetting ToSetting(TailscalePeer peer) => new()
    {
        Id = peer.Id,
        Name = peer.DisplayName,
        Ip = peer.IPv4 ?? "",
    };
}
