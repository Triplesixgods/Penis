[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $LocalExileRoot,
    [Parameter(Mandatory)] [string] $ClientExtenderRoot,
    [string] $Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$LocalExileRoot = (Resolve-Path -LiteralPath $LocalExileRoot).Path
$ClientExtenderRoot = (Resolve-Path -LiteralPath $ClientExtenderRoot).Path
$options = @('-c', 'Release', "-p:LocalExileRoot=$LocalExileRoot", "-p:ClientExtenderRoot=$ClientExtenderRoot")
& $Dotnet build (Join-Path $PSScriptRoot 'Server/UniversalItemEditor.Server.csproj') @options
if ($LASTEXITCODE) { throw 'Server build failed.' }
& $Dotnet build (Join-Path $PSScriptRoot 'Client/UniversalItemEditor.Client.csproj') @options
if ($LASTEXITCODE) { throw 'Client build failed.' }

$id = 'universal-item-editor'
$out = Join-Path $PSScriptRoot 'out'
$distribution = Join-Path $out 'UniversalItemEditor-0.1.0'
$server = Join-Path $distribution "Mods/Binaries/$id"
$client = Join-Path $distribution "Client/Mods/$id"
$nativeUi = Join-Path $client 'client/Metadata/UI/Mods'
New-Item -ItemType Directory -Force $server, $nativeUi | Out-Null
$manifest = Join-Path $PSScriptRoot 'mod.json'
Copy-Item -LiteralPath $manifest -Destination $server
Copy-Item -LiteralPath $manifest -Destination $client
foreach ($file in "$id.dll", 'LocalExile.Client.ServerBridge.dll', 'LocalExile.Client.Sdk.dll') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Server/bin/Release/net10.0/$file") -Destination $server
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Client/bin/Release/net10.0/$id.Client.dll") -Destination $client
$layout = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Client/Metadata/UI/Mods/UniversalItemEditor.ui') -Raw
Set-Content -LiteralPath (Join-Path $nativeUi 'UniversalItemEditor.ui') -Value $layout -Encoding Unicode -NoNewline
foreach ($file in 'README.md', 'TESTING.md') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $distribution
}
Copy-Item -LiteralPath (Join-Path $ClientExtenderRoot 'LICENSE') -Destination (Join-Path $distribution 'LICENSE-ClientExtender.txt')
$package = Join-Path $out 'UniversalItemEditor-0.1.0.zip'
Compress-Archive -Path (Join-Path $distribution '*') -DestinationPath $package -Force
Get-FileHash -LiteralPath $package -Algorithm SHA256
