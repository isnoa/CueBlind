<#
Registers a built NativeHost for the current user in all supported browsers. BROWSERS.md tells who reads which key.
#>
[CmdletBinding()]
param(
    [string]$NativeHostExe = (Join-Path $PSScriptRoot '..\src\CueBlind.NativeHost\bin\Release\net10.0\CueBlind.NativeHost.exe'),
    [string]$ManifestPath = (Join-Path $env:LOCALAPPDATA 'CueBlind\NativeMessaging\com.cueblind.native_host.manifest.json'),
    [switch]$GenerateOnly
)

$ErrorActionPreference = 'Stop'

$HostName = 'com.cueblind.native_host'
$ExtensionId = 'geademnohkliapiojhbpflfchfbnnjpl'
$AllowedOrigin = "chrome-extension://$ExtensionId/"
$ChromiumRegistryKeys = @(
    "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$HostName" # also Brave, Opera, Vivaldi
    "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$HostName"
)
$FirefoxAddonId = 'cueblind@isnoa.github.io'
$FirefoxRegistryKey = "HKCU:\Software\Mozilla\NativeMessagingHosts\$HostName"

$nativeHostFullPath = [System.IO.Path]::GetFullPath($NativeHostExe)
if (-not (Test-Path -LiteralPath $nativeHostFullPath -PathType Leaf)) {
    throw "NativeHost executable was not found: $nativeHostFullPath"
}
if ([System.IO.Path]::GetFileName($nativeHostFullPath) -ne 'CueBlind.NativeHost.exe') {
    throw "NativeHost executable must be named CueBlind.NativeHost.exe: $nativeHostFullPath"
}

$nativeHostDirectory = [System.IO.Path]::GetDirectoryName($nativeHostFullPath)
$agentPath = Join-Path $nativeHostDirectory 'CueBlind.Agent.exe'
if (-not (Test-Path -LiteralPath $agentPath -PathType Leaf)) {
    throw "CueBlind.Agent.exe was not found next to CueBlind.NativeHost.exe. Place both built executables and their dependencies in the same staging directory because ServerProcessVerifier expects CueBlind.Agent.exe in the NativeHost executable directory: $agentPath"
}

$manifestFullPath = [System.IO.Path]::GetFullPath($ManifestPath)
$manifestDirectory = [System.IO.Path]::GetDirectoryName($manifestFullPath)
if (-not [string]::IsNullOrWhiteSpace($manifestDirectory)) {
    New-Item -ItemType Directory -Path $manifestDirectory -Force | Out-Null
}

# The NativeHost accepts Firefox only with this file next to it.
$firefoxManifestFullPath = Join-Path $nativeHostDirectory "$HostName.firefox.json"

function Write-Manifest([string]$Path, [string]$AllowedKey, [string]$AllowedCaller) {
    $manifest = [ordered]@{
        name = $HostName
        description = 'CueBlind Native Messaging Host'
        path = $nativeHostFullPath
        type = 'stdio'
        $AllowedKey = @($AllowedCaller)
    }
    $json = $manifest | ConvertTo-Json -Depth 4
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $json + [Environment]::NewLine, $utf8NoBom)
    Write-Host "Manifest generated: $Path"
}

Write-Manifest $manifestFullPath 'allowed_origins' $AllowedOrigin
Write-Manifest $firefoxManifestFullPath 'allowed_extensions' $FirefoxAddonId
if ($GenerateOnly) {
    Write-Host "GenerateOnly specified; HKCU registry was not modified."
    return
}

foreach ($key in $ChromiumRegistryKeys) {
    New-Item -Path $key -Force | Out-Null
    Set-Item -Path $key -Value $manifestFullPath
    Write-Host "Registered $HostName at $key"
}

Write-Host "Allowed origin: $AllowedOrigin"

New-Item -Path $FirefoxRegistryKey -Force | Out-Null
Set-Item -Path $FirefoxRegistryKey -Value $firefoxManifestFullPath
Write-Host "Registered $HostName at $FirefoxRegistryKey"
Write-Host "Allowed Firefox add-on: $FirefoxAddonId"
