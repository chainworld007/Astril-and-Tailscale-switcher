using System.IO;
using TunnelSwitch.App.Shell;

// Renders src/TunnelSwitch.App/Assets/TunnelSwitch.ico from the same geometry the tray uses.
// Usage: dotnet run --project tools/IconGen -- [output.ico] [previewDirectory]
var output = args.Length > 0
    ? Path.GetFullPath(args[0])
    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "TunnelSwitch.App", "Assets", "TunnelSwitch.ico"));
var previews = args.Length > 1 ? Path.GetFullPath(args[1]) : null;

var thread = new Thread(() =>
{
    var frames = IconRenderer.IcoSizes
        .Select(size => (size, IconRenderer.EncodePng(IconRenderer.RenderAppIcon(size))))
        .ToList();

    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    File.WriteAllBytes(output, IcoWriter.Write(frames));
    Console.WriteLine($"Wrote {output} ({frames.Count} sizes)");

    if (previews is null)
    {
        return;
    }

    Directory.CreateDirectory(previews);
    foreach (var (size, png) in frames)
    {
        File.WriteAllBytes(Path.Combine(previews, $"app-{size}.png"), png);
    }

    var trayStates = new Dictionary<string, TrayIconState>
    {
        ["astrill"] = new(IconBranch.Full, IconBranch.Dim, false, false, false),
        ["tailscale"] = new(IconBranch.Dim, IconBranch.Full, false, false, false),
        ["direct"] = new(IconBranch.Dim, IconBranch.Dim, true, false, false),
        ["attention"] = new(IconBranch.Full, IconBranch.Dim, false, true, false),
        ["astrill-light"] = new(IconBranch.Full, IconBranch.Dim, false, false, true),
    };
    foreach (var (name, state) in trayStates)
    {
        foreach (var size in new[] { 16, 24, 32 })
        {
            File.WriteAllBytes(Path.Combine(previews, $"tray-{name}-{size}.png"), IconRenderer.EncodePng(IconRenderer.RenderTray(size, state)));
        }
    }

    Console.WriteLine($"Wrote previews to {previews}");
});
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
thread.Join();
