using TunnelSwitch.Core.Model;

namespace TunnelSwitch.App;

public sealed record CommandLineOptions
{
    public const string Usage = """
        Tunnel Switch

          TunnelSwitch.exe                          Open the window (starts the elevated instance if needed)
          TunnelSwitch.exe --mode astrill|tailscale|direct
                                                    Request a switch through the running instance
          TunnelSwitch.exe --status                 Read the running instance's status
          TunnelSwitch.exe --probe --console [--ip] [--json]
                                                    Print what the probes see. Read-only; no admin rights needed
          TunnelSwitch.exe --mode <mode> --console  Switch without the window (elevated terminal)
          TunnelSwitch.exe --gallery [--state <name>] [--export <dir>]
                                                    Show every UI state from design data (unelevated, read-only)
          TunnelSwitch.exe --check-install [--fix]  Find setup left by earlier versions (elevated terminal).
                                                    --fix repairs it; quit the tray app first
          TunnelSwitch.exe --uninstall-cleanup      Remove the logon task and give Astrill and Tailscale their autostart back
        """;

    public bool Console { get; init; }
    public bool Probe { get; init; }
    public bool Status { get; init; }
    public bool Json { get; init; }
    public bool IncludePublicIp { get; init; }
    public bool Gallery { get; init; }
    public string? GalleryState { get; init; }
    public string? GalleryExport { get; init; }
    public bool FirstRun { get; init; }
    public bool Background { get; init; }
    public bool UninstallCleanup { get; init; }
    public bool CheckInstall { get; init; }
    public bool Fix { get; init; }
    public bool Help { get; init; }
    public VpnMode? Mode { get; init; }
    public string? Error { get; init; }

    public static CommandLineOptions Parse(IReadOnlyList<string> args)
    {
        var options = new CommandLineOptions();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i].ToLowerInvariant();
            string? Next() => i + 1 < args.Count ? args[++i] : null;

            options = arg switch
            {
                "--console" => options with { Console = true },
                "--probe" => options with { Probe = true },
                "--status" => options with { Status = true },
                "--json" => options with { Json = true },
                "--ip" => options with { IncludePublicIp = true },
                "--gallery" => options with { Gallery = true },
                "--state" => Next() is { Length: > 0 } state && !state.StartsWith("--")
                    ? options with { GalleryState = state } : options with { Error = "--state needs a gallery state." },
                "--export" => Next() is { Length: > 0 } directory && !directory.StartsWith("--")
                    ? options with { GalleryExport = directory } : options with { Error = "--export needs a directory." },
                "--first-run" => options with { FirstRun = true },
                "--background" => options with { Background = true },
                "--uninstall-cleanup" => options with { UninstallCleanup = true },
                "--check-install" => options with { CheckInstall = true },
                "--fix" => options with { Fix = true },
                "--help" or "-h" or "/?" => options with { Help = true },
                "--mode" when options.Mode is null => ParseMode(options, Next()),
                _ => options with { Error = $"Unknown option {args[i]}." },
            };

            if (options.Error is not null)
            {
                return options;
            }
        }

        if (options.Probe && options.Mode is not null)
        {
            return options with { Error = "Use either --probe or --mode, not both." };
        }

        if (options.Gallery && (options.Probe || options.Mode is not null))
        {
            return options with { Error = "--gallery can't be combined with --probe or --mode." };
        }

        if (options.Fix && !options.CheckInstall)
        {
            return options with { Error = "--fix requires --check-install." };
        }

        var actions = new[] { options.Gallery, options.Probe, options.Status, options.UninstallCleanup,
            options.Mode.HasValue, options.Background, options.FirstRun, options.CheckInstall };
        if (actions.Count(a => a) > 1 || (options.Console && (options.Gallery || options.Background || options.FirstRun)))
        {
            return options with { Error = "Choose one action at a time." };
        }

        if ((options.GalleryState != null || options.GalleryExport != null) && !options.Gallery)
        {
            return options with { Error = "--state and --export require --gallery." };
        }

        if ((options.Json || options.IncludePublicIp) && !options.Probe)
        {
            return options with { Error = "--json and --ip require --probe." };
        }

        return options;
    }

    private static CommandLineOptions ParseMode(CommandLineOptions options, string? value) =>
        value?.ToLowerInvariant() switch
        {
            "astrill" => options with { Mode = VpnMode.Astrill },
            "tailscale" => options with { Mode = VpnMode.Tailscale },
            "direct" => options with { Mode = VpnMode.Direct },
            _ => options with { Error = $"--mode needs astrill, tailscale or direct (got \"{value}\")." },
        };
}
