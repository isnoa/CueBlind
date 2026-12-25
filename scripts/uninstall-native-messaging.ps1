<#
Undoes install-native-messaging.ps1 for all supported browsers. Use the same -NativeHostExe and -ManifestPath as there.
#>
[CmdletBinding()]
param(
    [string]$NativeHostExe = (Join-Path $PSScriptRoot '..\src\CueBlind.NativeHost\bin\Release\net10.0\CueBlind.NativeHost.exe'),
    [string]$ManifestPath = (Join-Path $env:LOCALAPPDATA 'CueBlind\NativeMessaging\com.cueblind.native_host.manifest.json')
)

$ErrorActionPreference = 'Stop'

$HostName = 'com.cueblind.native_host'
$RegistryKeys = @(
    "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$HostName"
    "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$HostName"
    "HKCU:\Software\Mozilla\NativeMessagingHosts\$HostName"
)
$manifestFullPath = [System.IO.Path]::GetFullPath($ManifestPath)
$firefoxManifestFullPath = Join-Path ([System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($NativeHostExe))) "$HostName.firefox.json"

foreach ($key in $RegistryKeys) {
    if (Test-Path -LiteralPath $key) {
        Remove-Item -LiteralPath $key -Force
        Write-Host "Removed registry key: $key"
    } else {
        Write-Host "Registry key not present: $key"
    }
}

foreach ($path in $manifestFullPath, $firefoxManifestFullPath) {
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        Remove-Item -LiteralPath $path -Force
        Write-Host "Removed manifest: $path"
    } else {
        Write-Host "Manifest not present: $path"
    }
}
