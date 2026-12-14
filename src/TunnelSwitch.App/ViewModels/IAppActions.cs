using TunnelSwitch.Core.Model;

namespace TunnelSwitch.App.ViewModels;

public enum AppPage
{
    Home,
    Settings,
    FirstRun,
}

/// <summary>What the window can ask the running app to do. The gallery uses a no-op implementation.</summary>
public interface IAppActions
{
    Task SwitchAsync(VpnMode mode);

    void Cancel();

    void StayDirect();

    Task RepairAsync();

    Task RefreshPublicIpAsync();

    Task<string> ExportDiagnosticsAsync();
    string? OpenLogs();

    /// <summary>Sends Astrill's hotkey once and reports whether the tunnel changed state.</summary>
    Task<string> TestHotkeyAsync(string hotkey);

    Task<string?> ApplyLaunchAtLoginAsync(bool enabled);

    void Navigate(AppPage page);

    void HideWindow();

    void Quit();
}

public sealed class NoOpActions : IAppActions
{
    public Task SwitchAsync(VpnMode mode) => Task.CompletedTask;

    public void Cancel()
    {
    }

    public void StayDirect()
    {
    }

    public Task RepairAsync() => Task.CompletedTask;

    public Task RefreshPublicIpAsync() => Task.CompletedTask;

    public Task<string> ExportDiagnosticsAsync() => Task.FromResult("Gallery mode doesn't write reports.");
    public string? OpenLogs() => "Gallery mode doesn't write logs.";

    public Task<string> TestHotkeyAsync(string hotkey) => Task.FromResult("Gallery mode doesn't send keys.");

    public Task<string?> ApplyLaunchAtLoginAsync(bool enabled) => Task.FromResult<string?>(null);

    public void Navigate(AppPage page) => Navigated?.Invoke(this, page);

    public void HideWindow()
    {
    }

    public void Quit()
    {
    }

    public event EventHandler<AppPage>? Navigated;
}
