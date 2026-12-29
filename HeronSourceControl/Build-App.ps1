#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$HeronRoot = (Join-Path $PSScriptRoot '../../Heron'),
    [string]$OutputRoot = (Join-Path $PSScriptRoot 'Binaries/HeronSourceControl'),
    [string]$Bindgen
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Windows x64 is required.' }
$HeronRoot = (Resolve-Path -LiteralPath $HeronRoot).Path
$project = Join-Path $PSScriptRoot 'App/HeronSourceControl.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected an X.Y.Z application version.' }
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$release = Join-Path $OutputRoot $version
if (Test-Path -LiteralPath $release) { throw "Version already exists: $release" }

# The application is self-contained. Its native core and assets are independent of the host plugin.
$options = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--nologo',
    '--configfile', (Join-Path $HeronRoot 'nuget.config'), "-p:HeronSourceRoot=$HeronRoot",
    '-p:CopyOutputSymbolsToPublishDirectory=false')
if ($Bindgen) { $options += "-p:Bindgen=$((Resolve-Path -LiteralPath $Bindgen).Path)" }
dotnet publish $project @options
if ($LASTEXITCODE) { throw 'HeronSourceControl publish failed.' }

$payload = Join-Path $PSScriptRoot 'App/bin/Release/net11.0/win-x64/publish'
$required = @('HeronSourceControl.exe', 'HeronSourceControl.dll', 'HeronSourceControl.Perforce.dll',
    'HeronSourceControl.runtimeconfig.json', 'coreclr.dll', 'gitdeck_core.dll', 'heron_syntax.dll',
    'libSkiaSharp.dll', 'libHarfBuzzSharp.dll', 'p4api.net.dll', 'p4bridge.dll', 'THIRD-PARTY/p4api.net-LICENSE.txt',
    'HeronUAssetDiff.Core.dll', 'UAssetAPI.dll', 'Assets/Fonts/ClientUi/NotoSansSC-400.ttf')
foreach ($name in $required) {
    if ((Get-Item -LiteralPath (Join-Path $payload $name)).Length -eq 0) { throw "Empty product file: $name" }
}
$files = Get-ChildItem -LiteralPath $payload -File -Recurse | Where-Object {
    $_.Extension -notin '.pdb', '.lib', '.exp' -and $_.Name -ne 'Microsoft.Web.WebView2.Core.xml'
}
[void][IO.Directory]::CreateDirectory($OutputRoot)
$archive = Join-Path $release 'HeronSourceControl-win-x64.zip'
$pending = Join-Path $OutputRoot ('.HeronSourceControl-' + [guid]::NewGuid().ToString('N') + '.zip')
try {
    $zip = [IO.Compression.ZipFile]::Open($pending, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $files) {
            $name = [IO.Path]::GetRelativePath($payload, $file.FullName).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $name)
        }
    } finally { $zip.Dispose() }
    $asset = [ordered]@{ size = (Get-Item -LiteralPath $pending).Length; sha256 = (Get-FileHash -LiteralPath $pending).Hash.ToLowerInvariant() }
    [void][IO.Directory]::CreateDirectory($release)
    [IO.File]::Move($pending, $archive)
    [ordered]@{ version = $version; app = $asset } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $release 'release.json') -Encoding utf8NoBOM
    Write-Host "$archive  $($asset.sha256)"
} finally { [IO.File]::Delete($pending) }
