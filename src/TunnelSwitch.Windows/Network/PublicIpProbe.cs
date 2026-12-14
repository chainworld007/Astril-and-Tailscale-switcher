using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Switching;

namespace TunnelSwitch.Windows.Network;

public static class PublicIpParsers
{
    /// <summary>Reads <c>ip=</c> and <c>loc=</c> from Cloudflare's /cdn-cgi/trace output.</summary>
    public static bool TryParseCloudflareTrace(string text, [NotNullWhen(true)] out string? ip, out string? countryCode)
    {
        ip = null;
        countryCode = null;
        foreach (var line in text.Split('\n'))
        {
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (key == "ip") ip = value;
            else if (key == "loc") countryCode = value;
        }

        if (ip is null || !IsIpv4(ip))
        {
            ip = null;
            return false;
        }

        if (countryCode is { Length: not 2 } || countryCode == "XX")
        {
            countryCode = null;
        }

        return true;
    }

    public static bool TryParseIpify(string json, [NotNullWhen(true)] out string? ip)
    {
        ip = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("ip", out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { } text
                && IsIpv4(text))
            {
                ip = text;
                return true;
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    public static string? CountryName(string? code)
    {
        if (code is null)
        {
            return null;
        }

        try
        {
            return new RegionInfo(code).EnglishName;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool IsIpv4(string text) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork;
}

/// <summary>
/// Looks up the public IPv4 address on a fresh connection that is forced onto IPv4, so an IPv6 path
/// that bypasses an IPv4-only tunnel can't answer for it.
/// </summary>
public sealed class PublicIpProbe(TimeProvider time, ILogger<PublicIpProbe>? logger = null) : IPublicIpProbe
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private enum Provider { Cloudflare, Ipify }

    public async Task<PublicIpInfo?> ProbeAsync(CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            ConnectCallback = ConnectIpv4Async,
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TunnelSwitch/0.1");

        var started = time.GetTimestamp();
        void Record(Provider provider, bool success, Exception? error = null) =>
            _logger.LogDebug(error, "{Event} {Provider} in {ElapsedMs:0.0} ms, success={Succeeded}",
                TraceKind.PublicIpCheck, provider, time.GetElapsedTime(started).TotalMilliseconds, success);

        try
        {
            var trace = await client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", ct).ConfigureAwait(false);
            if (PublicIpParsers.TryParseCloudflareTrace(trace, out var ip, out var code))
            {
                Record(Provider.Cloudflare, true);
                return new PublicIpInfo(ip, code, PublicIpParsers.CountryName(code), time.GetUtcNow(), "Cloudflare");
            }
            Record(Provider.Cloudflare, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Record(Provider.Cloudflare, false, ex);
        }

        started = time.GetTimestamp();
        try
        {
            var json = await client.GetStringAsync("https://api.ipify.org?format=json", ct).ConfigureAwait(false);
            if (PublicIpParsers.TryParseIpify(json, out var ip))
            {
                Record(Provider.Ipify, true);
                return new PublicIpInfo(ip, null, null, time.GetUtcNow(), "ipify");
            }
            Record(Provider.Ipify, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Record(Provider.Ipify, false, ex);
        }

        return null;
    }

    private static async ValueTask<Stream> ConnectIpv4Async(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, ct)
            .ConfigureAwait(false);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
