[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version = '0.1.3'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    $toolVersion = ([xml](Get-Content -LiteralPath 'Directory.Packages.props' -Raw)).Project.ItemGroup.PackageVersion |
        Where-Object { $_.Include -eq 'Velopack' } | Select-Object -ExpandProperty Version
    $toolPath = Join-Path $root ".tools\vpk-$toolVersion"
    $vpk = Join-Path $toolPath 'vpk.exe'
    if (!(Test-Path -LiteralPath $vpk)) {
        dotnet tool install vpk --version $toolVersion --tool-path $toolPath
        if ($LASTEXITCODE) { throw 'Could not install the repository-local packaging tool.' }
    }
    # A new staging directory prevents old binaries from leaking into the package.
    $stage = Join-Path $root ("artifacts\package\" + [guid]::NewGuid().ToString('N'))
    $publish = Join-Path $stage 'publish'
    $release = Join-Path $stage 'release'
    dotnet publish src/TunnelSwitch.App/TunnelSwitch.App.csproj -c Release -r win-x64 --self-contained true -p:Version=$Version -p:DebugType=None -o $publish
    if ($LASTEXITCODE) { throw 'Publish failed.' }
    & $vpk pack --packId TunnelSwitch --packVersion $Version --packTitle 'Tunnel Switch' --packAuthors 'Tunnel Switch' --packDir $publish --mainExe TunnelSwitch.exe --icon src/TunnelSwitch.App/Assets/TunnelSwitch.ico --runtime win-x64 --msi --instLocation PerMachine --outputDir $release
    if ($LASTEXITCODE) { throw 'Installer generation failed.' }
    $msi = Get-ChildItem -LiteralPath $release -Filter '*.msi' -File | Select-Object -First 1
    if (!$msi) { throw 'No MSI was generated.' }
    $destination = Join-Path $root 'artifacts'
    $name = "TunnelSwitch-$Version-win-x64.msi"
    $path = Join-Path $destination $name
    Copy-Item -LiteralPath $msi.FullName -Destination $path
    "$((Get-FileHash -LiteralPath $path).Hash)  $name" | Set-Content -LiteralPath "$path.sha256" -Encoding Ascii
    Write-Host "Created $path"
}
finally { Pop-Location }
