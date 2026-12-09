param(
    [ValidatePattern('^[0-9A-Za-z][0-9A-Za-z.+-]*$')]
    [string] $Version = '0.6.0-dev',
    [switch] $Server,
    [string] $Compiler = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$edition = if ($Server) { 'server' } else { 'desktop' }
$publish = Join-Path $artifacts "publish-$edition"
$output = Join-Path $artifacts 'installer'
if (Test-Path $publish) {
    Remove-Item $publish -Recurse -Force
}

dotnet publish (Join-Path $root 'src/DnsSwitcher.Admin') -c Release -r win-x64 --self-contained true -p:Version=$Version -o $publish
if (!$Server) {
    dotnet publish (Join-Path $root 'src/DnsSwitcher.App') -c Release -r win-x64 --self-contained true -p:Version=$Version -o $publish
}
dotnet publish (Join-Path $root 'src/DnsSwitcher.Cli') -c Release -r win-x64 --self-contained true -p:Version=$Version -o $publish
Copy-Item (Join-Path $root 'src/DnsSwitcher.App/Assets/dns-on.ico') (Join-Path $publish 'DnsSwitcher.ico')
$arguments = @("/DAppVersion=$Version", "/DPublishDirectory=$publish", "/DInstallerOutput=$output")
if ($Server) { $arguments += '/DServerBuild=1' }
& $Compiler @arguments (Join-Path $PSScriptRoot 'DnsSwitcher.iss')
