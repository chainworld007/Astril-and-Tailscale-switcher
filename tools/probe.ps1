[CmdletBinding()]
param(
    [string] $Exe = (Join-Path $PSScriptRoot '..\src\TunnelSwitch.App\bin\Release\net10.0-windows\TunnelSwitch.exe'),
    [string] $OutputDirectory = (Join-Path $PSScriptRoot 'captures'),
    [switch] $PublicIp
)
$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath $Exe -PathType Leaf)) { throw 'Build TunnelSwitch.slnx in Release first, or pass -Exe.' }
$arguments = @('--probe','--console','--json')
if ($PublicIp) { $arguments += '--ip' }
$lines = & $Exe @arguments | Out-String
$probeExit = $LASTEXITCODE
if (!$lines.Trim()) { throw "The read-only probe returned no data (exit $probeExit)." }
$report = $lines | ConvertFrom-Json
$errorsFound = @()
try {
    $routes = @(Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore |
        Select-Object InterfaceAlias,DestinationPrefix,NextHop,RouteMetric,InterfaceMetric |
        Sort-Object InterfaceAlias,DestinationPrefix,NextHop)
} catch { $errorsFound += "Routes unavailable. $_" }
try {
    $dns = @(Get-DnsClientServerAddress |
        Select-Object InterfaceAlias,AddressFamily,ServerAddresses | Sort-Object InterfaceAlias,AddressFamily)
} catch { $errorsFound += "DNS unavailable. $_" }
try {
    $nrpt = @(Get-DnsClientNrptRule |
        Select-Object Namespace,NameServers,DirectAccessDnsServers,DnsSecValidationRequired |
        Sort-Object { $_.Namespace -join ',' })
} catch { $errorsFound += "NRPT unavailable. $_" }
$record = [ordered]@{
    capturedUtc = [DateTime]::UtcNow.ToString('o')
    probe = $report
    routes = $routes
    dns = $dns
    nrpt = $nrpt
    errors = $errorsFound
}
$null = [IO.Directory]::CreateDirectory($OutputDirectory)
$path = Join-Path $OutputDirectory ("probe-{0:yyyyMMdd-HHmmss-fff}.json" -f [DateTime]::UtcNow)
$record | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $path -Encoding UTF8
Write-Host "Observed $($report.classification.mode). Local capture saved to $path"
if ($errorsFound.Count -or $probeExit) {
    throw "Incomplete capture. $($errorsFound -join ' ') $($report.snapshot.probeErrors -join ', ')"
}
Get-Item -LiteralPath $path
