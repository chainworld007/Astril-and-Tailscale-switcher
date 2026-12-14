[CmdletBinding(SupportsShouldProcess, ConfirmImpact='High')]
param(
    [ValidateRange(1,100)] [int] $Count = 5,
    [ValidateSet('WireGuard','StealthVpn')] [string] $Protocol = 'WireGuard',
    [string] $Exe = (Join-Path $PSScriptRoot '..\src\TunnelSwitch.App\bin\Release\net10.0-windows\TunnelSwitch.exe')
)
$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath $Exe -PathType Leaf)) { throw 'Build in Release or pass -Exe.' }
if (!$PSCmdlet.ShouldProcess("the active Windows connection", "Run $Count Astrill ($Protocol) to Tailscale round trips with periods of direct traffic")) { return }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run in an elevated PowerShell window.' }
if (Get-Process -Name TunnelSwitch -ErrorAction SilentlyContinue) { throw 'Quit Tunnel Switch in the tray first.' }
$directory = Join-Path $PSScriptRoot ("captures\roundtrip-{0:yyyyMMdd-HHmmss}" -f [DateTime]::UtcNow)
function Get-TunnelCapture {
    $file = & (Join-Path $PSScriptRoot 'probe.ps1') -Exe $Exe -OutputDirectory $directory
    Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json
}
function Invoke-TunnelMode([string] $Mode) {
    & $Exe --console --mode $Mode | Out-Host
    if ($LASTEXITCODE) { throw "Switch to $Mode failed (exit $LASTEXITCODE)." }
}
function Get-TunnelBaseline($Capture) {
    # Ignore per-connection host routes and interface indexes that change on adapter recreation.
    $defaults = @($Capture.routes | Where-Object { $_.DestinationPrefix -in '0.0.0.0/0','0.0.0.0/1','128.0.0.0/1' } |
        Select-Object InterfaceAlias,DestinationPrefix,NextHop)
    $dns = @($Capture.dns | Where-Object { $_.ServerAddresses.Count -gt 0 })
    [ordered]@{ defaults = $defaults; dns = $dns; nrpt = $Capture.nrpt } | ConvertTo-Json -Depth 10 -Compress
}
$initial = Get-TunnelCapture
if ($initial.probe.classification.mode -ne 'Astrill' -or $initial.probe.snapshot.astrill.protocol -ne $Protocol) {
    throw "Start with Astrill connected using $Protocol."
}
if (!$initial.probe.snapshot.tailscale.installed) { throw 'Install Tailscale and sign in before running round trips.' }
$baseline = Get-TunnelBaseline $initial
for ($i = 1; $i -le $Count; $i++) {
    Write-Host "Round trip $i of $Count"
    Invoke-TunnelMode 'tailscale'
    try {
        $away = Get-TunnelCapture
        if ($away.probe.classification.mode -ne 'Tailscale' -or !$away.probe.snapshot.tailscale.exitNode.online) {
            throw 'Tailscale exit node or egress failed verification.'
        }
    } finally {
        Invoke-TunnelMode 'astrill'
    }
    $back = Get-TunnelCapture
    if ($back.probe.classification.mode -ne 'Astrill' -or $back.probe.snapshot.astrill.protocol -ne $Protocol -or
        $back.probe.snapshot.astrill.adapterCount -ne 1 -or (Get-TunnelBaseline $back) -ne $baseline) {
        throw "Astrill, routes, DNS or NRPT changed. Compare the captures in $directory."
    }
}
Write-Host "$Count round trips passed for $Protocol."
