[CmdletBinding()]
param(
    [ValidateSet('Release','Debug')][string]$Configuration = 'Release',
    [string]$HeronRoot = (Join-Path $PSScriptRoot '../../Ksf/Heron'),
    [string]$OutputRoot = (Join-Path $PSScriptRoot '../Binaries')
)
$ErrorActionPreference = 'Stop'
$env:ProgramFiles = if ($env:ProgramFiles) { $env:ProgramFiles } else { 'C:\Program Files' }
${env:ProgramFiles(x86)} = if (${env:ProgramFiles(x86)}) { ${env:ProgramFiles(x86)} } else { 'C:\Program Files (x86)' }
$env:ProgramData = if ($env:ProgramData) { $env:ProgramData } else { 'C:\ProgramData' }

$HeronRoot = (Resolve-Path $HeronRoot).Path
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$project = Join-Path $PSScriptRoot 'Facade/Heron/Client.Plugin.SkillsManager/Heron.Plugin.SkillsManager.csproj'
$manifestPath = Join-Path (Split-Path $project) 'plugin.json'
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
$output = Join-Path $OutputRoot "$($manifest.id)/$($manifest.version)"
$archive = Join-Path $OutputRoot "$($manifest.id)-$($manifest.version).zip"
$staging = Join-Path $OutputRoot ('.skills-manager-' + [guid]::NewGuid().ToString('N'))

try {
    & dotnet publish $project -c $Configuration --configfile (Join-Path $HeronRoot 'nuget.config') `
        "-p:HeronSourceRoot=$HeronRoot" --no-self-contained -o $staging --nologo
    if ($LASTEXITCODE -ne 0) { throw "SkillsManager plugin build failed: $LASTEXITCODE" }

    $deps = Join-Path $staging 'Heron.Plugin.SkillsManager.deps.json'
    $depsText = Get-Content $deps -Raw
    if ($depsText.Contains('lib/net8.0/Markdig.dll')) {
        [IO.File]::WriteAllText($deps, $depsText.Replace('lib/net8.0/Markdig.dll', 'lib/netstandard2.1/Markdig.dll'))
    }
    $markdig = [System.Reflection.Assembly]::LoadFile((Join-Path $staging 'Markdig.dll'))
    if ($markdig.GetReferencedAssemblies() | Where-Object Name -eq 'System.Collections.Immutable') {
        throw 'Packaged Markdig must not require the host to bind an exact Immutable version'
    }

    # The host provides Avalonia, AvaloniaEdit, FluentIcons, Semi, Heron.*, Roslyn, WebView2, Velopack, CommunityToolkit.Mvvm, Microsoft.Extensions.*, Serilog, System.*
    $shared = '^(Avalonia(?:\.|Edit$|$)|Irihi\.Avalonia\.|MicroCom\.|FluentIcons\.|Semi\.|Heron(?:AI)?\.|CommunityToolkit\.Mvvm$|Microsoft\.(?:Extensions\.|CodeAnalysis|Web\.WebView2)|Serilog(?:\.|$)|Velopack$|System\.)'
    Get-ChildItem $staging -File | Where-Object {
        ($_.Extension -eq '.dll' -and $_.BaseName -match $shared -and $_.BaseName -ne 'Heron.Plugin.SkillsManager') -or
        $_.Extension -in '.pdb','.xml','.exe' -or $_.Name -like '*.runtimeconfig.json'
    } | Remove-Item

    # Remove satellite localization folders for host-provided assemblies (e.g. AvaloniaEdit.resources.dll)
    Get-ChildItem $staging -Directory | Where-Object { $_.Name -ne 'runtimes' } | Remove-Item -Recurse -Force
    $runtimes = Join-Path $staging 'runtimes'
    if (Test-Path $runtimes) {
        Remove-Item $runtimes -Recurse -Force
    }

    foreach ($file in 'plugin.json', 'navigation.png', 'icon.png', 'Heron.Plugin.SkillsManager.dll', 'Heron.Plugin.SkillsManager.deps.json', 'SkillsManager.Workbench.dll', 'Markdig.dll') {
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
