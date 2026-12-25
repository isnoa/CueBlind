[CmdletBinding()]
param(
    [string]$NativeHostExe = (Join-Path $PSScriptRoot '..\src\KeyShield.NativeHost\bin\Release\net10.0\KeyShield.NativeHost.exe'),
    [string]$ManifestPath = (Join-Path $env:LOCALAPPDATA 'KeyShield\NativeMessaging\com.keyshield.native_host.manifest.json'),
    [switch]$GenerateOnly
)

$ErrorActionPreference = 'Stop'

$HostName = 'com.keyshield.native_host'
$ExtensionId = 'geademnohkliapiojhbpflfchfbnnjpl'
$AllowedOrigin = "chrome-extension://$ExtensionId/"
$RegistryKey = "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$HostName"

$nativeHostFullPath = [System.IO.Path]::GetFullPath($NativeHostExe)
if (-not (Test-Path -LiteralPath $nativeHostFullPath -PathType Leaf)) {
    throw "NativeHost executable was not found: $nativeHostFullPath"
}
if ([System.IO.Path]::GetFileName($nativeHostFullPath) -ne 'KeyShield.NativeHost.exe') {
    throw "NativeHost executable must be named KeyShield.NativeHost.exe: $nativeHostFullPath"
}

$nativeHostDirectory = [System.IO.Path]::GetDirectoryName($nativeHostFullPath)
$agentPath = Join-Path $nativeHostDirectory 'KeyShield.Agent.exe'
if (-not (Test-Path -LiteralPath $agentPath -PathType Leaf)) {
    throw "KeyShield.Agent.exe was not found next to KeyShield.NativeHost.exe. Place both built executables and their dependencies in the same staging directory because ServerProcessVerifier expects KeyShield.Agent.exe in the NativeHost executable directory: $agentPath"
}

$manifestFullPath = [System.IO.Path]::GetFullPath($ManifestPath)
$manifestDirectory = [System.IO.Path]::GetDirectoryName($manifestFullPath)
if (-not [string]::IsNullOrWhiteSpace($manifestDirectory)) {
    New-Item -ItemType Directory -Path $manifestDirectory -Force | Out-Null
}

$manifest = [ordered]@{
    name = $HostName
    description = 'KeyShield Native Messaging Host'
    path = $nativeHostFullPath
    type = 'stdio'
    allowed_origins = @($AllowedOrigin)
}
$json = $manifest | ConvertTo-Json -Depth 4
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($manifestFullPath, $json + [Environment]::NewLine, $utf8NoBom)

Write-Host "Manifest generated: $manifestFullPath"
if ($GenerateOnly) {
    Write-Host "GenerateOnly specified; HKCU registry was not modified."
    return
}

New-Item -Path $RegistryKey -Force | Out-Null
Set-Item -Path $RegistryKey -Value $manifestFullPath
Write-Host "Registered $HostName at $RegistryKey"
Write-Host "Allowed origin: $AllowedOrigin"
