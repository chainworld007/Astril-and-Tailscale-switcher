using System.ComponentModel;
using System.ServiceProcess;
using TunnelSwitch.Core.Model;
using Windows.Win32;
using Windows.Win32.System.Services;

namespace TunnelSwitch.Windows.Services;

public readonly record struct ServiceSnapshot(bool Installed, ServiceRunState State, ServiceStartType StartType);

public static class WindowsServiceControl
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;

    public static ServiceSnapshot Query(string name)
    {
        using var controller = new ServiceController(name);
        try
        {
            return new ServiceSnapshot(true, Map(controller.Status), Map(controller.StartType));
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            return new ServiceSnapshot(false, ServiceRunState.NotInstalled, ServiceStartType.Unknown);
        }
    }

    public static async Task StartAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        using var controller = new ServiceController(name);
        if (controller.Status is not (ServiceControllerStatus.Running or ServiceControllerStatus.StartPending))
        {
            controller.Start();
        }

        await WaitForAsync(controller, ServiceControllerStatus.Running, timeout, ct).ConfigureAwait(false);
    }

    public static async Task StopAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        using var controller = new ServiceController(name);
        if (controller.Status == ServiceControllerStatus.Stopped)
        {
            return;
        }

        if (controller.Status != ServiceControllerStatus.StopPending)
        {
            controller.Stop();
        }

        await WaitForAsync(controller, ServiceControllerStatus.Stopped, timeout, ct).ConfigureAwait(false);
    }

    public static void SetStartType(string name, ServiceStartType startType)
    {
        var nativeType = startType switch
        {
            ServiceStartType.Automatic => SERVICE_START_TYPE.SERVICE_AUTO_START,
            ServiceStartType.Manual => SERVICE_START_TYPE.SERVICE_DEMAND_START,
            ServiceStartType.Disabled => SERVICE_START_TYPE.SERVICE_DISABLED,
            _ => throw new ArgumentOutOfRangeException(nameof(startType)),
        };

        using var manager = PInvoke.OpenSCManager(null, null, ScManagerConnect);
        if (manager.IsInvalid)
        {
            throw new Win32Exception();
        }

        using var service = PInvoke.OpenService(manager, name, ServiceQueryConfig | ServiceChangeConfig);
        if (service.IsInvalid)
        {
            throw new Win32Exception();
        }

        if (!PInvoke.ChangeServiceConfig(
                service,
                ENUM_SERVICE_TYPE.SERVICE_NO_CHANGE,
                nativeType,
                SERVICE_ERROR.SERVICE_NO_CHANGE,
                null, null, null, null, null, null))
        {
            throw new Win32Exception();
        }
    }

    private static async Task WaitForAsync(ServiceController controller, ServiceControllerStatus wanted, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            controller.Refresh();
            if (controller.Status == wanted)
            {
                return;
            }

            if (DateTime.UtcNow >= until)
            {
                throw new System.TimeoutException($"{controller.ServiceName} is {controller.Status}, not {wanted}, after {timeout.TotalSeconds:0} s.");
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private static ServiceRunState Map(ServiceControllerStatus status) => status switch
    {
        ServiceControllerStatus.Stopped => ServiceRunState.Stopped,
        ServiceControllerStatus.StartPending => ServiceRunState.StartPending,
        ServiceControllerStatus.Running => ServiceRunState.Running,
        ServiceControllerStatus.StopPending => ServiceRunState.StopPending,
        _ => ServiceRunState.Other,
    };

    private static ServiceStartType Map(ServiceStartMode mode) => mode switch
    {
        ServiceStartMode.Automatic => ServiceStartType.Automatic,
        ServiceStartMode.Manual => ServiceStartType.Manual,
        ServiceStartMode.Disabled => ServiceStartType.Disabled,
        _ => ServiceStartType.Unknown,
    };
}
