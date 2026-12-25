<#
Builds artifacts\KeyShield-Setup-<version>.exe. The version is the one in the extension manifest.
Needs Inno Setup 7 (https://jrsoftware.org/isdl.php). The .NET runtime is included in the installer.
#>
[CmdletBinding()]
param(
    [string]$InnoCompiler = (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe'),
    # Uses names of its own, so that the installer can be tried next to an installed KeyShield.
    [switch]$TestBuild
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifacts = Join-Path $root 'artifacts'
$app = Join-Path $artifacts 'app'

if (-not (Test-Path -LiteralPath $InnoCompiler -PathType Leaf)) {
    throw "Inno Setup compiler was not found: $InnoCompiler"
}

$version = (Get-Content -LiteralPath (Join-Path $root 'src\KeyShield.Browser\manifest.json') -Raw | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Unexpected version in the extension manifest: $version"
}

if (Test-Path -LiteralPath $app) {
    Remove-Item -LiteralPath $app -Recurse -Force
}

# The Agent comes last: its runtime contains everything the NativeHost needs, and more.
foreach ($project in 'KeyShield.NativeHost', 'KeyShield.Agent') {
    # Without symbols, because they contain the paths of this computer.
    dotnet publish (Join-Path $root "src\$project") -c Release -r win-x64 --self-contained true -o $app `
        "-p:FileVersion=$version" "-p:InformationalVersion=$version" -p:DebugType=none -p:SatelliteResourceLanguages=ko -nologo -v quiet
    if ($LASTEXITCODE -ne 0) {
        throw "Publishing $project failed."
    }
}

Copy-Item -LiteralPath (Join-Path $root 'src\KeyShield.Browser') -Destination (Join-Path $app 'extension') -Recurse
Copy-Item -Path (Join-Path $root 'installer\com.keyshield.native_host.json'), (Join-Path $root 'installer\chrome-guide.html') -Destination $app

# The license of .NET asks for these two files next to the runtime.
$runtime = (Get-Content -LiteralPath (Join-Path $app 'KeyShield.Agent.runtimeconfig.json') -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks |
    Where-Object name -eq 'Microsoft.WindowsDesktop.App'
$packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$licenses = New-Item -ItemType Directory -Path (Join-Path $app 'licenses\dotnet') -Force
foreach ($name in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
    Copy-Item -LiteralPath (Join-Path $packages "microsoft.netcore.app.runtime.win-x64\$($runtime.version)\$name") -Destination $licenses
}

Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $app 'licenses\KeyShield.txt')

$options = @("/DAppVersion=$version", "/DSourceDir=$app", "/O$artifacts", '/Qp')
if ($TestBuild) {
    $options += '/DTestBuild'
}

& $InnoCompiler @options (Join-Path $root 'installer\KeyShield.iss')
if ($LASTEXITCODE -ne 0) {
    throw 'Building the installer failed.'
}

Get-ChildItem -LiteralPath $artifacts -Filter '*-Setup-*.exe' | ForEach-Object {
    '{0}  {1:N1} MB  SHA256 {2}' -f $_.Name, ($_.Length / 1MB), (Get-FileHash -LiteralPath $_.FullName).Hash
}
