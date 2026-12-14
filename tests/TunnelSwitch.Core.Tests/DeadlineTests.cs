using Microsoft.Extensions.Time.Testing;
using TunnelSwitch.Core.Switching;

namespace TunnelSwitch.Core.Tests;

public class DeadlineTests
{
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public void Expires_after_the_timeout()
    {
        using var deadline = new Deadline(_time, TimeSpan.FromSeconds(10));

        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.False(deadline.Expired);
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.True(deadline.Expired);
        Assert.True(deadline.Token.IsCancellationRequested);
    }

    [Fact]
    public void Sleep_does_not_count_and_resume_adds_grace()
    {
        using var deadline = new Deadline(_time, TimeSpan.FromSeconds(10));
        _time.Advance(TimeSpan.FromSeconds(4));

        deadline.Pause();
        _time.Advance(TimeSpan.FromHours(2));
        Assert.False(deadline.Expired);
        Assert.False(deadline.Token.IsCancellationRequested);

        deadline.Resume(TimeSpan.FromSeconds(30));
        _time.Advance(TimeSpan.FromSeconds(35));
        Assert.False(deadline.Expired);
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.True(deadline.Expired);
    }

    [Fact]
    public void Resume_without_pause_changes_nothing()
    {
        using var deadline = new Deadline(_time, TimeSpan.FromSeconds(10));

        deadline.Resume(TimeSpan.FromSeconds(30));
        _time.Advance(TimeSpan.FromSeconds(10));

        Assert.True(deadline.Expired);
    }
}
