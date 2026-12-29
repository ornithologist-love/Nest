#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$HeronRoot = (Join-Path $PSScriptRoot '../../Heron'),
    [string]$OutputRoot = (Join-Path $PSScriptRoot 'Binaries'),
    [string]$Bindgen
)

$ErrorActionPreference = 'Stop'
$publish = @{
    AppProject = "$PSScriptRoot/App/HeronSourceControl.csproj"
    PluginProject = "$PSScriptRoot/Facade/Heron/Client.Plugin.SourceControl/Heron.Plugin.SourceControl.csproj"
    OutputRoot = $OutputRoot
    RequiredFiles = @(
        'HeronSourceControl.exe', 'libSkiaSharp.dll', 'libHarfBuzzSharp.dll',
        'HeronSourceControl.dll', 'coreclr.dll', 'gitdeck_core.dll', 'heron_syntax.dll',
        'HeronSourceControl.Perforce.dll', 'p4api.net.dll', 'p4bridge.dll', 'UAssetAPI.dll', 'HeronUAssetDiff.Core.dll',
        'Assets/Fonts/ClientUi/GoogleSans-400.ttf', 'Assets/Fonts/ClientUi/NotoSansSC-400.ttf'
    )
}
if ($Bindgen) { $publish.AppArguments = @("-p:Bindgen=$((Resolve-Path -LiteralPath $Bindgen).Path)") }
& "$HeronRoot/Source/ClientFramework/Packaging/Publish-ApplicationPlugin.ps1" @publish
