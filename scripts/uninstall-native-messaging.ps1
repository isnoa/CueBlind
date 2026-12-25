[CmdletBinding()]
param(
    [string]$ManifestPath = (Join-Path $env:LOCALAPPDATA 'KeyShield\NativeMessaging\com.keyshield.native_host.manifest.json')
)

$ErrorActionPreference = 'Stop'

$HostName = 'com.keyshield.native_host'
$RegistryKey = "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$HostName"
$manifestFullPath = [System.IO.Path]::GetFullPath($ManifestPath)

if (Test-Path -LiteralPath $RegistryKey) {
    Remove-Item -LiteralPath $RegistryKey -Force
    Write-Host "Removed registry key: $RegistryKey"
} else {
    Write-Host "Registry key not present: $RegistryKey"
}

if (Test-Path -LiteralPath $manifestFullPath -PathType Leaf) {
    Remove-Item -LiteralPath $manifestFullPath -Force
    Write-Host "Removed manifest: $manifestFullPath"
} else {
    Write-Host "Manifest not present: $manifestFullPath"
}
