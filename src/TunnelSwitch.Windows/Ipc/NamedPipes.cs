using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Ipc;

namespace TunnelSwitch.Windows.Ipc;

public static class PipeNames
{
    public static string ForCurrentUser() => $"TunnelSwitch-{Elevation.CurrentUserSid}";
}

/// <summary>
/// Accepts typed commands from unelevated instances of the same user. The signed-in user may read
/// and write; only Administrators may create pipe instances, so an unelevated process can't host the
/// pipe in the elevated instance's place.
/// </summary>
public sealed class PipeServer(
    Func<PipeRequest, CancellationToken, Task<PipeResponse>> handler,
    ILogger<PipeServer>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public async Task RunAsync(CancellationToken ct)
    {
        var name = PipeNames.ForCurrentUser();
        var security = BuildSecurity();
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 1024, 1024, security);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Pipe {Name} is already taken; retrying", name);
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                continue;
            }

            await using (server.ConfigureAwait(false))
            {
                try
                {
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    await HandleAsync(server, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Pipe client went away");
                }
            }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var line = await PipeLines.ReadLineAsync(server, PipeProtocol.MaxMessageLength, limit.Token).ConfigureAwait(false);
        PipeResponse response;
        if (PipeProtocol.TryDecodeRequest(line, out var request))
        {
            _logger.LogInformation("Pipe command {Command} {Mode}", request.Command, request.Mode);
            response = await handler(request, ct).ConfigureAwait(false);
        }
        else
        {
            _logger.LogWarning("Rejected a malformed pipe message");
            response = new PipeResponse(false, "Unknown command.");
        }

        await PipeLines.WriteLineAsync(server, PipeProtocol.Encode(response), limit.Token).ConfigureAwait(false);
    }

    private static PipeSecurity BuildSecurity()
    {
        var security = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The current user has no SID.");
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }
}

public static class PipeClient
{
    /// <returns>The response, or null when no elevated instance is listening.</returns>
    public static async Task<PipeResponse?> SendAsync(PipeRequest request, TimeSpan timeout, CancellationToken ct = default)
    {
        await using var client = new NamedPipeClientStream(".", PipeNames.ForCurrentUser(), PipeAccessRights.ReadWrite,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            await client.ConnectAsync(timeout, ct).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await PipeLines.WriteLineAsync(client, PipeProtocol.Encode(request), limit.Token).ConfigureAwait(false);
            var line = await PipeLines.ReadLineAsync(client, 4096, limit.Token).ConfigureAwait(false);
            return PipeProtocol.DecodeResponse(line);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is UnauthorizedAccessException or IOException or OperationCanceledException)
        {
            return null;
        }
    }
}

public static class PipeLines
{
    public static async Task<string?> ReadLineAsync(Stream stream, int maxLength, CancellationToken ct)
    {
        var bytes = new List<byte>(128);
        var buffer = new byte[1];
        while (bytes.Count <= maxLength * 4)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0 || buffer[0] == (byte)'\n')
            {
                break;
            }

            bytes.Add(buffer[0]);
        }

        if (bytes.Count == 0)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\r');
        return text.Length > maxLength ? null : text;
    }

    public static async Task WriteLineAsync(Stream stream, string line, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
