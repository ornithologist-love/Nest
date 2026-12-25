[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Install')]
param(
    [Parameter(ParameterSetName = 'Install')]
    [string]$ProviderPath = (Join-Path $PSScriptRoot 'OpenMind.Thumbnail.dll'),
    [Parameter(ParameterSetName = 'Remove', Mandatory)]
    [switch]$Remove
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell on Windows.' }
$classes = 'HKCU:\Software\Classes'
$clsid = '{6B191725-D641-4E23-916B-716209834B67}'
$category = '{E357FCCD-A995-4576-B01F-234630154E96}'
$serverKey = "$classes\CLSID\$clsid"
$handlerKey = "$classes\.omind\shellex\$category"
$registered = if (Test-Path -LiteralPath $handlerKey) { (Get-Item -LiteralPath $handlerKey).GetValue('') }
if ($Remove) {
    if (!$PSCmdlet.ShouldProcess('.omind', 'Unregister OpenMind thumbnails for current user')) { return }
    if ($registered -eq $clsid) { Remove-Item -LiteralPath $handlerKey }
    if (Test-Path -LiteralPath $serverKey) { Remove-Item -LiteralPath $serverKey -Recurse }
} else {
    if ($registered -and $registered -ne $clsid) { throw 'Another .omind thumbnail provider is already configured.' }
    $source = (Resolve-Path -LiteralPath $ProviderPath).Path
    if (!$PSCmdlet.ShouldProcess('.omind', 'Register OpenMind thumbnails for current user')) { return }
    # Keep the DLL in a stable user-local location; immutable names avoid replacing a DLL loaded by the shell.
    $hash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    $homeDir = Join-Path $env:LOCALAPPDATA "OpenMind\Thumbnail\$hash"
    $target = Join-Path $homeDir 'OpenMind.Thumbnail.dll'
    New-Item -ItemType Directory -Force $homeDir | Out-Null
    if (!(Test-Path -LiteralPath $target)) { Copy-Item -LiteralPath $source -Destination $target }
    if ((Get-FileHash -LiteralPath $target).Hash -ne $hash) { throw 'Installed provider hash mismatch.' }
    New-Item -Path "$serverKey\InprocServer32" -Force | Out-Null
    Set-Item -LiteralPath $serverKey -Value 'OpenMind Thumbnail Provider'
    Set-Item -LiteralPath "$serverKey\InprocServer32" -Value $target
    New-ItemProperty -LiteralPath "$serverKey\InprocServer32" -Name ThreadingModel -Value Apartment -PropertyType String -Force | Out-Null
    New-Item -Path $handlerKey -Force | Out-Null
    Set-Item -LiteralPath $handlerKey -Value $clsid
}
if (!('OpenMindShellNotify' -as [type])) {
    Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class OpenMindShellNotify { [DllImport("shell32.dll")] public static extern void SHChangeNotify(int id, uint flags, IntPtr a, IntPtr b); }'
}
[OpenMindShellNotify]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
if ($Remove) { 'OpenMind thumbnails unregistered.' } else { "OpenMind thumbnails registered: $target" }
