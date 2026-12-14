using Microsoft.Win32;
using TunnelSwitch.Core.Ports;

namespace TunnelSwitch.App.Hosting;

public sealed class PowerEvents : IPowerEvents, IDisposable
{
    public PowerEvents()
    {
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public event EventHandler? Suspending;

    public event EventHandler? Resumed;

    public void Dispose() => SystemEvents.PowerModeChanged -= OnPowerModeChanged;

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            Suspending?.Invoke(this, EventArgs.Empty);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            Resumed?.Invoke(this, EventArgs.Empty);
        }
    }
}
