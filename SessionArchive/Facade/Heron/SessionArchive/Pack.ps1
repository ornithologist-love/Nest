$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Heron.Plugin.SessionArchive.csproj'
$manifest = Get-Content (Join-Path $PSScriptRoot 'plugin.json') -Raw | ConvertFrom-Json
$output = Join-Path $PSScriptRoot '../../../.work/SessionArchive'
$publish = Join-Path $output 'publish'
dotnet publish $project -c Release -o $publish @args
if ($LASTEXITCODE) { throw 'Plugin publish failed' }
$zip = Join-Path $output "$($manifest.id)-$($manifest.version).zip"
$package = Join-Path $output 'plugin'
[IO.Directory]::CreateDirectory($package) | Out-Null
# Ship the CLI dependency closure. Avalonia and the plugin SDK come from the host.
$assets = @('plugin.json','navigation.png','icon.png','Heron.Plugin.SessionArchive.dll','Heron.Plugin.SessionArchive.deps.json',
    'Heron.SessionArchive.runtimeconfig.json','Heron.SessionArchive.deps.json','e_sqlite3.dll','recall.py','worker.py')
$deps = Get-Content -Raw -LiteralPath (Join-Path $publish 'Heron.SessionArchive.deps.json') | ConvertFrom-Json -AsHashtable
foreach ($library in $deps.targets[$deps.runtimeTarget.name].Values) {
    foreach ($entry in $library.runtime.Keys) {
        if ($entry -like '*.dll') { $assets += [IO.Path]::GetFileName($entry) }
    }
}
$assets = $assets | Sort-Object -Unique
# The locally loaded package must match the ZIP exactly, even when dependencies change.
$package = (Resolve-Path -LiteralPath $package).ProviderPath
if ($package -ne [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../.work/SessionArchive/plugin'))) {
    throw 'Invalid package directory'
}
foreach ($dir in @($package, (Split-Path -Parent $package), (Split-Path -Parent (Split-Path -Parent $package)))) {
    if ((Get-Item -LiteralPath $dir).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected link in output' }
}
foreach ($file in Get-ChildItem -LiteralPath $package -File -Filter '*.dll') {
    if ($file.Name -notin $assets) { Remove-Item -LiteralPath $file.FullName -Force }
}
foreach ($asset in $assets) { Copy-Item -LiteralPath (Join-Path $publish $asset) -Destination $package -Force }
Compress-Archive -LiteralPath ($assets | ForEach-Object { Join-Path $package $_ }) -DestinationPath $zip -Force
Write-Output ([IO.Path]::GetFullPath($zip))

# The MCP SDK uses different shared assemblies. Keep those out of the desktop package.
$mcp = Join-Path $PSScriptRoot '../../../Source/SessionArchive.MCP/Heron.SessionArchive.MCP.csproj'
dotnet publish $mcp -c Release -r win-x64 --self-contained false -o (Join-Path $output 'mcp') @args
if ($LASTEXITCODE) { throw 'Memory MCP publish failed' }
