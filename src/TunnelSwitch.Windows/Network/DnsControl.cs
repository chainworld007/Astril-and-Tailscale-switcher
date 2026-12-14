using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Ports;

namespace TunnelSwitch.Windows.Network;

public sealed partial class DnsControl(ILogger<DnsControl>? logger = null) : IDnsControl
{
    public const string TestHost = "www.msftconnecttest.com";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public Task FlushAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (!DnsFlushResolverCache())
        {
            _logger.LogWarning("DnsFlushResolverCache failed");
        }
    }, ct);

    public async Task<bool> CanResolveAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(TestHost, AddressFamily.InterNetwork, limit.Token).ConfigureAwait(false);
            return addresses.Length > 0;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "Resolving {Host} failed", TestHost);
            return false;
        }
    }

    [LibraryImport("dnsapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DnsFlushResolverCache();
}

/// <summary>Raises one event two seconds after the last address or availability change.</summary>
public sealed class NetworkEvents : Core.Ports.INetworkEvents, IDisposable
{
    private readonly Timer _debounce;

    public NetworkEvents()
    {
        _debounce = new Timer(_ => NetworkChanged?.Invoke(this, EventArgs.Empty));
        NetworkChange.NetworkAddressChanged += OnChanged;
        NetworkChange.NetworkAvailabilityChanged += OnChanged;
    }

    public event EventHandler? NetworkChanged;

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnChanged;
        _debounce.Dispose();
    }

    private void OnChanged(object? sender, EventArgs e) =>
        _debounce.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
}
