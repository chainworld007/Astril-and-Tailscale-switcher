using TunnelSwitch.Core.Ipc;
using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Core.Tests;

public class PipeProtocolTests
{
    [Theory]
    [InlineData("""{"command":"ShowWindow"}""", PipeCommand.ShowWindow, null)]
    [InlineData("""{"command":"GetStatus"}""", PipeCommand.GetStatus, null)]
    [InlineData("""{"command":"SwitchMode","mode":"Tailscale"}""", PipeCommand.SwitchMode, VpnMode.Tailscale)]
    public void Accepts_the_typed_commands(string line, PipeCommand command, VpnMode? mode)
    {
        Assert.True(PipeProtocol.TryDecodeRequest(line, out var request));
        Assert.Equal(new PipeRequest(command, mode), request);
    }

    [Fact]
    public void Encoded_requests_round_trip()
    {
        var line = PipeProtocol.Encode(new PipeRequest(PipeCommand.SwitchMode, VpnMode.Astrill));

        Assert.True(PipeProtocol.TryDecodeRequest(line, out var request));
        Assert.Equal(new PipeRequest(PipeCommand.SwitchMode, VpnMode.Astrill), request);
    }

    [Theory]
    [InlineData("""{"command":"SwitchMode"}""")]
    [InlineData("""{"command":"ShowWindow","mode":"Astrill"}""")]
    [InlineData("""{"command":"SwitchMode","mode":"Astrill","hotkey":"Ctrl+A"}""")]
    [InlineData("""{"command":"SwitchMode","mode":"C:\\evil.exe"}""")]
    [InlineData("""{"command":1}""")]
    [InlineData("""{"command":"RunProcess"}""")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData(null)]
    public void Rejects_anything_else(string? line)
    {
        Assert.False(PipeProtocol.TryDecodeRequest(line, out var request));
        Assert.Null(request);
    }

    [Fact]
    public void Rejects_oversized_messages()
    {
        var line = $$"""{"command":"ShowWindow","x":"{{new string('a', PipeProtocol.MaxMessageLength)}}"}""";

        Assert.False(PipeProtocol.TryDecodeRequest(line, out _));
    }

    [Fact]
    public void Responses_round_trip()
    {
        var line = PipeProtocol.Encode(new PipeResponse(true, "Astrill"));

        Assert.Equal(new PipeResponse(true, "Astrill"), PipeProtocol.DecodeResponse(line));
    }
}
