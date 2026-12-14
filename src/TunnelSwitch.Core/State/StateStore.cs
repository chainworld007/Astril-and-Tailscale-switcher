using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Core.State;

/// <summary>Holds the current <see cref="AppSnapshot"/> and publishes each new immutable copy.</summary>
public sealed class StateStore
{
    private readonly object _gate = new();
    private AppSnapshot _current;

    public StateStore(VpnMode desired = VpnMode.Direct, DateTimeOffset? modeSince = null)
    {
        _current = new AppSnapshot(new IdleState(desired, false), desired, modeSince, null, null, null);
    }

    public event EventHandler<AppSnapshot>? Changed;

    public AppSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public void Update(Func<AppSnapshot, AppSnapshot> change)
    {
        AppSnapshot next;
        lock (_gate)
        {
            next = change(_current);
            if (ReferenceEquals(next, _current))
            {
                return;
            }

            _current = next;
        }

        Changed?.Invoke(this, next);
    }

    public void SetState(AppState state) => Update(c => c with { State = state });

    public void SetSystem(SystemSnapshot system) =>
        Update(c => c with { System = system, Effective = ModeClassifier.Classify(system) });

    public void SetPublicIp(PublicIpInfo? ip) =>
        Update(c => c.System is null ? c : c with { System = c.System with { PublicIp = ip } });

    public void SetDesired(VpnMode mode, DateTimeOffset since) =>
        Update(c => c with { Desired = mode, ModeSince = since });

    public void SetDrift(DriftIssue? drift) =>
        Update(c => Equals(c.Drift, drift) ? c : c with { Drift = drift });
}
