using System.Collections.Concurrent;
using System.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security.WinTrust;

namespace TunnelSwitch.Windows.Security;

/// <summary>Signer names seen on the binaries Tunnel Switch runs. Astrill ships under two companies.</summary>
public static class Publishers
{
    public const string Tailscale = "Tailscale Inc.";
    public const string AstrillApp = "Veloxee Corp.";
    public const string AstrillTools = "Astrill Systems Corp.";
}

public interface IExecutableVerifier
{
    /// <summary>Throws <see cref="SecurityException"/> unless the file is under Program Files and signed by the expected publisher.</summary>
    void EnsureTrusted(string path, string expectedPublisher);
}

public sealed class ExecutableVerifier(ILogger<ExecutableVerifier>? logger = null) : IExecutableVerifier
{
    private const int CryptERevocationOffline = unchecked((int)0x80092013);
    private const int CertERevocationFailure = unchecked((int)0x800B010E);
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly ConcurrentDictionary<(string Path, DateTime Written, string Publisher), bool> _trusted = new();

    public void EnsureTrusted(string path, string expectedPublisher)
    {
        var full = Path.GetFullPath(path);
        var name = Path.GetFileName(full);
        KnownPaths.RequireInstalledExecutable(full);
        var file = new FileInfo(full);

        var key = (full.ToUpperInvariant(), file.LastWriteTimeUtc, expectedPublisher);
        if (_trusted.ContainsKey(key))
        {
            return;
        }

        var status = VerifySignature(full);
        if (status is CryptERevocationOffline or CertERevocationFailure)
        {
            _logger.LogWarning("Revocation for {File} couldn't be checked offline; accepting the cached chain", name);
        }
        else if (status != 0)
        {
            throw new SecurityException($"{name} failed its signature check (0x{status:X8}).");
        }

        var signer = SignerName(full);
        if (!string.Equals(signer, expectedPublisher, StringComparison.Ordinal))
        {
            throw new SecurityException($"{name} is signed by \"{signer}\", not \"{expectedPublisher}\".");
        }

        _trusted[key] = true;
    }

    private static string SignerName(string path)
    {
#pragma warning disable SYSLIB0057
        using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
        return certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
    }

    private static unsafe int VerifySignature(string path)
    {
        fixed (char* filePath = path)
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)sizeof(WINTRUST_FILE_INFO),
                pcwszFilePath = filePath,
            };

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)sizeof(WINTRUST_DATA),
                dwUIChoice = WINTRUST_DATA_UICHOICE.WTD_UI_NONE,
                fdwRevocationChecks = WINTRUST_DATA_REVOCATION_CHECKS.WTD_REVOKE_WHOLECHAIN,
                dwUnionChoice = WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_FILE,
                dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_VERIFY,
                dwProvFlags = WINTRUST_DATA_PROVIDER_FLAGS.WTD_CACHE_ONLY_URL_RETRIEVAL
                    | WINTRUST_DATA_PROVIDER_FLAGS.WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT,
            };
            data.Anonymous.pFile = &fileInfo;

            var action = GenericVerifyV2;
            var result = PInvoke.WinVerifyTrust(default(HWND), ref action, &data);

            data.dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_CLOSE;
            PInvoke.WinVerifyTrust(default(HWND), ref action, &data);
            return result;
        }
    }
}
