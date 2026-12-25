<#
Builds the Firefox extension from the one for Chrome, which stays as it is:
  artifacts\firefox                        folder for about:debugging and web-ext
  artifacts\CueBlind-Firefox-<version>.zip the same as a package. Firefox installs it permanently only once Mozilla signed it.
Both browsers run the same code. Only the manifest differs, and it is made here.
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts')
)

$ErrorActionPreference = 'Stop'
$source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src\CueBlind.Browser'))
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$output = [IO.Path]::GetFullPath($output)
$folder = Join-Path $output 'firefox'

# Not Get-Content: Windows PowerShell would read the Korean text with the code page of the computer.
$manifest = [IO.File]::ReadAllText((Join-Path $source 'manifest.json')) | ConvertFrom-Json
if ($manifest.version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Unexpected version in the extension manifest: $($manifest.version)"
}

# The ID of the Chrome extension comes from "key". Firefox has no service workers for extensions.
$manifest.PSObject.Properties.Remove('minimum_chrome_version')
$manifest.PSObject.Properties.Remove('key')
$manifest.background = [ordered]@{ scripts = @($manifest.background.service_worker) }
$manifest | Add-Member -NotePropertyName 'browser_specific_settings' -NotePropertyValue ([ordered]@{
    gecko = [ordered]@{
        # The NativeHost and its manifest accept exactly this ID.
        id = 'cueblind@isnoa.github.io'
        # Firefox shows the user the next entry before the installation since version 140, on Android since 142.
        strict_min_version = '142.0'
        # Mozilla asks for it, because the address of a login or payment page goes to the CueBlind program on the
        # same computer. It goes nowhere else.
        data_collection_permissions = [ordered]@{ required = @('browsingActivity') }
    }
})

if (Test-Path -LiteralPath $folder) {
    Remove-Item -LiteralPath $folder -Recurse -Force
}

New-Item -ItemType Directory -Path $folder -Force | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $folder -Recurse
[IO.File]::WriteAllText(
    (Join-Path $folder 'manifest.json'),
    ($manifest | ConvertTo-Json -Depth 8) + "`n",
    (New-Object Text.UTF8Encoding($false)))

# Not Compress-Archive: it writes backslashes into the names, which Mozilla refuses.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$package = Join-Path $output "CueBlind-Firefox-$($manifest.version).zip"
if (Test-Path -LiteralPath $package) {
    Remove-Item -LiteralPath $package -Force
}

$zip = [IO.Compression.ZipFile]::Open($package, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem -LiteralPath $folder -Recurse -File | Sort-Object FullName) {
        $name = $file.FullName.Substring($folder.Length + 1).Replace('\', '/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $name)
    }
}
finally {
    $zip.Dispose()
}

Write-Output "Folder:  $folder"
Write-Output "Package: $package"
