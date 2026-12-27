#requires -Version 7.2
[CmdletBinding()]
param(
    [ValidateSet('All', 'HeronSnapshot', 'HeronSourceControl')][string]$Tool = 'All',
    [string]$HeronRoot = (Join-Path $PSScriptRoot '../Heron'),
    [string]$OutputRoot = (Join-Path $PSScriptRoot 'Binaries/DesktopTools'),
    [string]$Bindgen
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Build the Windows desktop tools on Windows x64.' }
$HeronRoot = (Resolve-Path -LiteralPath $HeronRoot).Path
$OutputRoot = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputRoot)).FullName
$staging = [IO.Directory]::CreateDirectory((Join-Path $OutputRoot ('.build-' + [guid]::NewGuid().ToString('N')))).FullName
$tools = if ($Tool -eq 'All') { 'HeronSnapshot', 'HeronSourceControl' } else { $Tool }
$common = @('-c', 'Release', '-m:1', '--nologo', '--configfile', (Join-Path $HeronRoot 'nuget.config'),
    "-p:HeronSourceRoot=$HeronRoot", '-p:CopyOutputSymbolsToPublishDirectory=false')

function Assert-Payload([string]$Folder, [string[]]$Files) {
    foreach ($path in $Files) {
        $item = Get-Item -LiteralPath (Join-Path $Folder $path)
        if ($item.PSIsContainer -or $item.Length -eq 0) { throw "Missing product file: $path" }
    }
}

function Write-ToolArchive([string]$Directory, [string]$Name) {
    $temp = Join-Path $staging $Name
    [IO.Compression.ZipFile]::CreateFromDirectory($Directory, $temp, [IO.Compression.CompressionLevel]::Optimal, $false)
    $target = Join-Path $OutputRoot $Name
    [IO.File]::Copy($temp, $target, $true)
    Write-Host "$target  $((Get-FileHash -Algorithm SHA256 -LiteralPath $target).Hash)"
}

try {
    foreach ($product in $tools) {
        $short = $product.Substring('Heron'.Length)
        $appProject = Join-Path $PSScriptRoot "$product/App/$product.csproj"
        $pluginProject = Join-Path $PSScriptRoot "$product/Facade/Heron/Client.Plugin.$short/Heron.Plugin.$short.csproj"
        $app = Join-Path $staging "$short/app-publish"
        $facade = Join-Path $staging "$short/plugin-publish"
        $package = Join-Path $staging "$short/package"
        $payload = [IO.Directory]::CreateDirectory((Join-Path $package 'App')).FullName
        $extra = @()
        if ($product -eq 'HeronSourceControl' -and $Bindgen) {
            $extra += "-p:Bindgen=$((Resolve-Path -LiteralPath $Bindgen).Path)"
        }
        dotnet publish $appProject @common @extra -r win-x64 --self-contained true -o $app
        if ($LASTEXITCODE) { throw "$product publish failed." }
        dotnet publish $pluginProject @common --no-self-contained -o $facade
        if ($LASTEXITCODE) { throw "$product plugin publish failed." }

        $manifest = Get-Content -LiteralPath (Join-Path $facade 'plugin.json') -Raw | ConvertFrom-Json
        $module = $manifest.modules[0].assembly
        $files = @('plugin.json', 'icon.png', 'navigation.png', $module, [IO.Path]::ChangeExtension($module, 'deps.json'))
        Assert-Payload $facade $files
        foreach ($file in $files) { Copy-Item -LiteralPath (Join-Path $facade $file) -Destination $package }

        foreach ($file in (Get-ChildItem -LiteralPath $app -File -Recurse)) {
            if ($file.Extension -in '.pdb', '.lib', '.exp' -or $file.Name -eq 'Microsoft.Web.WebView2.Core.xml') { continue }
            $target = Join-Path $payload ([IO.Path]::GetRelativePath($app, $file.FullName))
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.File]::Copy($file.FullName, $target)
        }
        Assert-Payload $payload @("$product.exe", 'libSkiaSharp.dll', 'libHarfBuzzSharp.dll')
        if ($product -eq 'HeronSnapshot') {
            Assert-Payload $payload @('HeronSnapshot.Tray.exe', 'onnxruntime.dll', 'onnxruntime_providers_shared.dll',
                'models/v5/ch_PP-OCRv5_mobile_det.onnx', 'models/v5/ch_ppocr_mobile_v2.0_cls_infer.onnx',
                'models/ch/ch_PP-OCRv5_rec_mobile.onnx', 'models/ch/ppocrv5_dict.txt')
        } else {
            Assert-Payload $payload @('HeronSourceControl.dll', 'coreclr.dll', 'gitdeck_core.dll', 'heron_syntax.dll',
                'p4api.net.dll', 'p4bridge.dll', 'UAssetAPI.dll', 'HeronUAssetDiff.Core.dll',
                'Assets/Fonts/ClientUi/GoogleSans-400.ttf', 'Assets/Fonts/ClientUi/NotoSansSC-400.ttf')
        }
        Write-ToolArchive $package "$($manifest.id)-$($manifest.version)-win-x64.zip"
        if ($Tool -eq 'All') {
            $portable = [IO.Directory]::CreateDirectory((Join-Path $staging 'portable')).FullName
            Copy-Item -LiteralPath $payload -Destination (Join-Path $portable $product) -Recurse
        }
    }
    if ($Tool -eq 'All') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'DesktopTools/Start.txt') -Destination $portable
        Write-ToolArchive $portable 'NestTools-win-x64.zip'
    }
}
finally {
    $resolved = (Resolve-Path -LiteralPath $staging).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $OutputRoot -and [IO.Path]::GetFileName($resolved) -match '^\.build-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
