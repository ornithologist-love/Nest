#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$HeronRoot = (Join-Path $PSScriptRoot '../../Heron'),
    [string]$OutputRoot = (Join-Path $PSScriptRoot 'Binaries')
)

$ErrorActionPreference = 'Stop'
$publish = @{
    AppProject = "$PSScriptRoot/App/HeronSnapshot.csproj"
    PluginProject = "$PSScriptRoot/Facade/Heron/Client.Plugin.Snapshot/Heron.Plugin.Snapshot.csproj"
    OutputRoot = $OutputRoot
    RequiredFiles = @(
        'HeronSnapshot.exe', 'libSkiaSharp.dll', 'libHarfBuzzSharp.dll',
        'HeronSnapshot.Tray.exe', 'onnxruntime.dll', 'onnxruntime_providers_shared.dll',
        'models/v5/ch_PP-OCRv5_mobile_det.onnx', 'models/v5/ch_ppocr_mobile_v2.0_cls_infer.onnx',
        'models/ch/ch_PP-OCRv5_rec_mobile.onnx', 'models/ch/ppocrv5_dict.txt'
    )
}
& "$HeronRoot/Source/ClientFramework/Packaging/Publish-ApplicationPlugin.ps1" @publish
