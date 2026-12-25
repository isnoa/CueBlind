<#
Tells whether the Firefox store already has an extension that works with this source. Needed only before a release
that raises MinExtensionVersion or CurrentSchemaVersion in src\CueBlind.Contracts\Ipc\ProtocolConstants.cs. Any other
release can go out while Mozilla still reviews the extension.

Asks the public API of addons.mozilla.org, without a key. Exit code 0: yes, 1: not yet, 2: no answer.
#>
[CmdletBinding()]
param(
    # By default the version that the source asks for.
    [string]$Minimum,
    # Only tests use another address.
    [string]$Api = 'https://addons.mozilla.org/api/v5/addons/addon/'
)

$ErrorActionPreference = 'Stop'
$addon = 'cueblind@isnoa.github.io'
if (-not $Minimum) {
    $constants = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\src\CueBlind.Contracts\Ipc\ProtocolConstants.cs'))
    if ($constants -notmatch 'MinExtensionVersion = "(\d+\.\d+\.\d+)"') {
        throw 'MinExtensionVersion was not found.'
    }
    $Minimum = $Matches[1]
}

Write-Output "Needed:   $Minimum"
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $answer = Invoke-RestMethod -Uri "$Api$addon/" -TimeoutSec 20
}
catch {
    $status = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 }
    if ($status -in 401, 403, 404) {
        # Mozilla answers this way for an extension that is not public.
        Write-Output 'Approved: none, the extension is not public in the store'
        exit 1
    }
    Write-Output "Approved: unknown, the store did not answer ($status)"
    exit 2
}

$approved = $answer.current_version.version
if ($approved -notmatch '^\d+\.\d+\.\d+$') {
    Write-Output 'Approved: unknown, the answer has no version'
    exit 2
}

Write-Output "Approved: $approved"
if ([version]$approved -lt [version]$Minimum) {
    Write-Output 'Not yet: most users of Firefox would only see that an update is waiting.'
    exit 1
}
Write-Output 'Ready.'
exit 0
