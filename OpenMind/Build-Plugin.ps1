[CmdletBinding()]
param(
    [ValidateSet('Release','Debug')][string]$Configuration = 'Release',
    [string]$HeronRoot = (Join-Path $PSScriptRoot '../../Ksf/Heron'),
    [string]$OutputRoot = (Join-Path $PSScriptRoot '../Binaries')
)
$ErrorActionPreference = 'Stop'
$HeronRoot = (Resolve-Path $HeronRoot).Path
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$project = Join-Path $PSScriptRoot 'Facade/Heron/Client.Plugin.OpenMind/Heron.Plugin.OpenMind.csproj'
$manifestPath = Join-Path (Split-Path $project) 'plugin.json'
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
# Avalonia resolves avares URIs by assembly name across all live load contexts.
$editorAssembly = "OpenMind.Editor.v$($manifest.version)"
$output = Join-Path $OutputRoot "$($manifest.id)/$($manifest.version)"
$archive = Join-Path $OutputRoot "$($manifest.id)-$($manifest.version).zip"
$staging = Join-Path $OutputRoot ('.openmind-' + [guid]::NewGuid().ToString('N'))
try {
    & dotnet publish $project -c $Configuration --configfile (Join-Path $HeronRoot 'nuget.config') `
        "-p:HeronSourceRoot=$HeronRoot" "-p:OpenMindPluginAssembly=$editorAssembly" --no-self-contained -o $staging --nologo
    if ($LASTEXITCODE -ne 0) { throw "OpenMind plugin build failed: $LASTEXITCODE" }

    $deps = Join-Path $staging 'Heron.Plugin.OpenMind.deps.json'
    $depsText = Get-Content $deps -Raw
    if (!$depsText.Contains('lib/net8.0/Markdig.dll')) { throw 'Unexpected Markdig publish asset' }
    [IO.File]::WriteAllText($deps, $depsText.Replace('lib/net8.0/Markdig.dll', 'lib/netstandard2.1/Markdig.dll'))
    $markdig = [System.Reflection.Assembly]::LoadFile((Join-Path $staging 'Markdig.dll'))
    if ($markdig.GetReferencedAssemblies() | Where-Object Name -eq 'System.Collections.Immutable') {
        throw 'Packaged Markdig must not require the host to bind an exact Immutable version'
    }

    # The host provides these assemblies. SkiaSharp is private (including its win-x64 native asset).
    $shared = '^(Avalonia(?:\.|$)|FluentIcons\.|Semi\.|Heron(?:AI)?\.|CommunityToolkit\.Mvvm$|Microsoft\.Extensions\.|Serilog$)'
    Get-ChildItem $staging -File | Where-Object {
        ($_.Extension -eq '.dll' -and $_.BaseName -match $shared -and $_.BaseName -ne 'Heron.Plugin.OpenMind') -or
        $_.Extension -in '.pdb','.xml','.exe' -or $_.Name -like '*.runtimeconfig.json'
    } | Remove-Item
    $runtimes = Join-Path $staging 'runtimes'
    if (Test-Path $runtimes) {
        Get-ChildItem $runtimes -Directory | Where-Object Name -ne 'win-x64' | Remove-Item -Recurse
        Get-ChildItem -LiteralPath $runtimes -File -Recurse -Filter '*.pdb' | Remove-Item
    }
    foreach ($file in 'plugin.json', 'navigation.png', 'icon.png', 'Heron.Plugin.OpenMind.dll', 'Heron.Plugin.OpenMind.deps.json', "$editorAssembly.dll", 'SkiaSharp.dll', 'runtimes/win-x64/native/libSkiaSharp.dll') {
        if (!(Test-Path (Join-Path $staging $file) -PathType Leaf)) { throw "Missing plugin payload: $file" }
    }
    New-Item -ItemType Directory -Path (Split-Path $output) -Force | Out-Null
    if (Test-Path $output) { Remove-Item $output -Recurse -Force }
    Move-Item -LiteralPath $staging -Destination $output
    $zipStaging = "$archive.tmp"
    if (Test-Path $zipStaging) { Remove-Item $zipStaging }
    [IO.Compression.ZipFile]::CreateFromDirectory($output, $zipStaging, [IO.Compression.CompressionLevel]::Optimal, $false)
    [IO.File]::Move($zipStaging, $archive, $true)
    Write-Output "Plugin: $output"
    Write-Output "Local import: $archive"
}
finally {
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
}
