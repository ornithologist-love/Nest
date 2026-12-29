#Requires -Version 7.2
[CmdletBinding()]
param([string]$DotNetPath = 'dotnet')

$ErrorActionPreference = 'Stop'
$vendor = $PSScriptRoot
$dotnet = (Get-Command $DotNetPath -CommandType Application).Source
$snapshot = Get-Content -LiteralPath (Join-Path $vendor 'snapshot.json') -Raw | ConvertFrom-Json
$commit = $snapshot.commit
# Upstream archive for the snapshot commit. The original managed DLL remains the default.
$archiveHash = '4a15494358f952b9ebeb3dbcd2f7b6a019113b7666a61f1c0a68912c82f678d7'
$output = Join-Path $vendor 'NativeAot'
$assembly = Join-Path $output 'UAssetAPI.dll'
$manifest = Join-Path $output 'build.json'

function Get-Sha256([string]$path) {
    (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Replace-Expected([string]$text, [string]$before, [string]$after) {
    $start = $text.IndexOf($before, [StringComparison]::Ordinal)
    if ($start -lt 0 -or $start -ne $text.LastIndexOf($before, [StringComparison]::Ordinal)) {
        throw "Expected exactly one matching source fragment: $before"
    }
    $text.Replace($before, $after)
}

foreach ($dependency in $snapshot.files) {
    if ((Get-Sha256 (Join-Path $vendor $dependency.name)) -ne $dependency.sha256) {
        throw "Dependency checksum mismatch: $($dependency.name)"
    }
}

$staging = [IO.Directory]::CreateTempSubdirectory('heron-uassetapi-nativeaot-').FullName
$staging = [IO.Path]::GetFullPath($staging)
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$tempPrefix = [IO.Path]::Combine($tempRoot, 'heron-uassetapi-nativeaot-')
if (-not $staging.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Unexpected UAssetAPI staging directory: $staging"
}

Push-Location -LiteralPath $staging
try {
    $sdk = (& $dotnet --version).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the vendor build SDK version.' }
    $patchHash = Get-Sha256 $PSCommandPath
    $snapshotHash = Get-Sha256 (Join-Path $vendor 'snapshot.json')
    if ((Test-Path -LiteralPath $assembly -PathType Leaf) -and (Test-Path -LiteralPath $manifest -PathType Leaf)) {
        try { $existing = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json }
        catch { $existing = $null }
        if ($null -ne $existing -and $existing.sdk -eq $sdk -and $existing.patch -eq $patchHash -and $existing.snapshot -eq $snapshotHash `
                -and (Get-Sha256 $assembly) -eq $existing.sha256) {
            Write-Host "Native AOT UAssetAPI: $assembly"
            return
        }
    }

    $archive = Join-Path $staging 'UAssetAPI.zip'
    Invoke-WebRequest -Uri "https://codeload.github.com/atenfyr/UAssetAPI/zip/$commit" -OutFile $archive
    if ((Get-Sha256 $archive) -ne $archiveHash) { throw "UAssetAPI source archive checksum mismatch for $commit." }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $staging)
    $source = Join-Path $staging "UAssetAPI-$commit/UAssetAPI"
    $serializerPath = Join-Path $source 'MainSerializer.cs'
    $serializer = Get-Content -LiteralPath $serializerPath -Raw
    # Capture the shipped reader's effective registry on CoreCLR. Static constructors
    # and the exact serialization flags must agree with the pinned managed build.
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $vendor 'Newtonsoft.Json.dll'))
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $vendor 'ZstdSharp.dll'))
    $managedAssembly = [Reflection.Assembly]::LoadFrom((Join-Path $vendor 'UAssetAPI.dll'))
    $managedSerializer = $managedAssembly.GetType('UAssetAPI.MainSerializer', $true)
    $managedRegistry = $managedSerializer.GetProperty('PropertyTypeRegistry', [Reflection.BindingFlags]'Static,NonPublic').GetValue($null)
    if ($managedRegistry.Count -eq 0) { throw 'Could not read the managed UAssetAPI property registry.' }
    $entries = foreach ($entry in $managedRegistry.GetEnumerator() | Sort-Object Key -CaseSensitive) {
        $entryType = $entry.Value.GetType()
        $propertyType = $entryType.GetField('PropertyType', [Reflection.BindingFlags]'Instance,NonPublic').GetValue($entry.Value)
        $customStruct = $entryType.GetField('HasCustomStructSerialization', [Reflection.BindingFlags]'Instance,NonPublic').GetValue($entry.Value)
        if ($entry.Key -notmatch '^[A-Za-z0-9_]+$' -or $propertyType.FullName -notmatch '^[A-Za-z0-9_.+]+$' -or
            $propertyType.Assembly -ne $managedAssembly) {
            throw "Unexpected UAssetAPI registry entry: $($entry.Key)"
        }
        $typeName = 'global::' + $propertyType.FullName.Replace('+', '.')
        $structFlag = if ($customStruct) { 'true' } else { 'false' }
        '            ["{0}"] = new() {{ PropertyType = typeof({1}), HasCustomStructSerialization = {2}, Creator = static name => new {1}(name) }},' `
            -f $entry.Key, $typeName, $structFlag
    }
    $registryStart = $serializer.IndexOf('            _propertyTypeRegistry = new Dictionary<string, RegistryEntry>();', [StringComparison]::Ordinal)
    $registryEnd = $serializer.IndexOf('            // Fetch the current git commit while we''re here', [StringComparison]::Ordinal)
    if ($registryStart -lt 0 -or $registryEnd -le $registryStart) { throw 'The pinned property registry source changed.' }
    $registryCode = "            _propertyTypeRegistry = new Dictionary<string, RegistryEntry>`n            {`n$($entries -join "`n")`n            };`n`n"
    $serializer = Replace-Expected $serializer $serializer.Substring($registryStart, $registryEnd - $registryStart) $registryCode
    Set-Content -LiteralPath $serializerPath -Value $serializer -NoNewline -Encoding utf8
    Write-Host "Generated $($entries.Count) UAssetAPI property registrations from the pinned managed DLL."

    $readerPath = Join-Path $source 'AssetBinaryReader.cs'
    $reader = Get-Content -LiteralPath $readerPath -Raw
    $reader = Replace-Expected $reader 'var len = -length * 2;' 'var len = checked(-length * 2);'
    Set-Content -LiteralPath $readerPath -Value $reader -NoNewline -Encoding utf8

    $projectPath = Join-Path $source 'UAssetAPI.csproj'
    [xml]$project = Get-Content -LiteralPath $projectPath -Raw
    foreach ($package in $project.SelectNodes('/Project/ItemGroup/PackageReference[@Include="ZstdSharp.Port" or @Include="Newtonsoft.Json"]')) {
        $name = if ($package.Include -eq 'ZstdSharp.Port') { 'ZstdSharp' } else { $package.Include }
        $reference = $project.CreateElement('Reference')
        $reference.SetAttribute('Include', $name)
        $hintPath = $project.CreateElement('HintPath')
        $hintPath.InnerText = Join-Path $vendor "$name.dll"
        $null = $reference.AppendChild($hintPath)
        $null = $package.ParentNode.ReplaceChild($reference, $package)
    }
    $gitCommit = $project.SelectSingleNode('/Project/Target[@Name="BeforeBuildMigrated"]')
    $null = $gitCommit.RemoveChild($gitCommit.SelectSingleNode('Exec'))
    $gitCommit.SelectSingleNode('WriteLinesToFile').SetAttribute('Lines', $commit)
    $project.Save($projectPath)

    $built = Join-Path $staging 'out'
    & $dotnet build $projectPath --configuration Release --output $built --nologo `
        -p:Nullable=disable -p:GeneratePackageOnBuild=false -p:GenerateDocumentationFile=false `
        -p:DebugType=None -p:DebugSymbols=false -p:Deterministic=true "-p:PathMap=$staging=/_/UAssetAPI"
    if ($LASTEXITCODE -ne 0) { throw "Vendor UAssetAPI build failed: $LASTEXITCODE" }

    $outputDirectory = New-Item -ItemType Directory -Force $output
    if ($outputDirectory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Native AOT UAssetAPI output must be local to the vendor directory: $output"
    }
    $transaction = [Guid]::NewGuid().ToString('N')
    $pendingAssembly = Join-Path $output "$transaction.dll.tmp"
    $pendingManifest = Join-Path $output "$transaction.json.tmp"
    try {
        [IO.File]::Copy((Join-Path $built 'UAssetAPI.dll'), $pendingAssembly)
        [ordered]@{
            commit = $commit
            archive = $archiveHash
            sdk = $sdk
            patch = $patchHash
            snapshot = $snapshotHash
            sha256 = Get-Sha256 $pendingAssembly
        } | ConvertTo-Json | Set-Content -LiteralPath $pendingManifest -Encoding utf8
        [IO.File]::Move($pendingAssembly, $assembly, $true)
        [IO.File]::Move($pendingManifest, $manifest, $true)
    } finally {
        [IO.File]::Delete($pendingAssembly)
        [IO.File]::Delete($pendingManifest)
    }
    Write-Host "Native AOT UAssetAPI: $assembly"
} finally {
    Pop-Location
    Remove-Item -LiteralPath $staging -Recurse -Force
}
