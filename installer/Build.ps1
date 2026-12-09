param(
    [ValidatePattern('^[0-9A-Za-z][0-9A-Za-z.+-]*$')]
    [string] $Version = '0.1.0',
    [string] $Compiler = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$publish = Join-Path $artifacts 'publish'
$output = Join-Path $artifacts 'installer'
if (Test-Path $publish) {
    Remove-Item $publish -Recurse -Force
}

dotnet publish (Join-Path $root 'src/DnsSwitcher.Admin') -c Release -r win-x64 --self-contained true -o $publish
dotnet publish (Join-Path $root 'src/DnsSwitcher.App') -c Release -r win-x64 --self-contained true -o $publish
dotnet publish (Join-Path $root 'src/DnsSwitcher.Cli') -c Release -r win-x64 --self-contained true -o $publish
Copy-Item (Join-Path $root 'src/DnsSwitcher.App/Assets/dns-on.ico') (Join-Path $publish 'DnsSwitcher.ico')
& $Compiler "/DAppVersion=$Version" "/DPublishDirectory=$publish" "/DInstallerOutput=$output" (Join-Path $PSScriptRoot 'DnsSwitcher.iss')
