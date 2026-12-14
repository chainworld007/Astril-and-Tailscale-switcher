using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Core.Ipc;

public enum PipeCommand
{
    ShowWindow,
    SwitchMode,
    GetStatus,
}

public sealed record PipeRequest([property: JsonRequired] PipeCommand Command, VpnMode? Mode = null);

public sealed record PipeResponse(bool Ok, string? Message = null);

/// <summary>
/// The only messages an unelevated process can send to the elevated instance. Anything that is not
/// one of these commands, including extra fields, is rejected.
/// </summary>
public static class PipeProtocol
{
    public const int MaxMessageLength = 256;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    public static string Encode(PipeRequest request) => JsonSerializer.Serialize(request, Options);

    public static string Encode(PipeResponse response) => JsonSerializer.Serialize(response, Options);

    public static bool TryDecodeRequest(string? line, [NotNullWhen(true)] out PipeRequest? request)
    {
        request = null;
        if (string.IsNullOrEmpty(line) || line.Length > MaxMessageLength)
        {
            return false;
        }

        try
        {
            var decoded = JsonSerializer.Deserialize<PipeRequest>(line, Options);
            if (decoded is null || !Enum.IsDefined(decoded.Command))
            {
                return false;
            }

            var needsMode = decoded.Command == PipeCommand.SwitchMode;
            if (needsMode != decoded.Mode.HasValue || (decoded.Mode is { } mode && !Enum.IsDefined(mode)))
            {
                return false;
            }

            request = decoded;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static PipeResponse? DecodeResponse(string? line)
    {
        if (string.IsNullOrEmpty(line) || line.Length > 4096)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PipeResponse>(line, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
