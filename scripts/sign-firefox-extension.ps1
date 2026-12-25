<#
Builds the Firefox extension and sends it to Mozilla (addons.mozilla.org).

  -Channel listed    for the store. Mozilla shows it there once it is approved, and Firefox updates it by itself.
  -Channel unlisted  gives artifacts\*.xpi for passing on a file. Firefox does not update that one.

The API key and secret come from https://addons.mozilla.org/developers/addon/api/key/ and are read only from the
environment variables WEB_EXT_API_KEY and WEB_EXT_API_SECRET. Never write them into a file of this repository.
Mozilla accepts each version only once, whatever the channel. Needs Node.js.
#>
[CmdletBinding()]
param(
    [ValidateSet('listed', 'unlisted')]
    [string]$Channel = 'listed',
    # Only checks the package with the rules of Mozilla. Needs no key and sends nothing.
    [switch]$LintOnly
)

$ErrorActionPreference = 'Stop'
$webExt = 'web-ext@10.10.0'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifacts = Join-Path $root 'artifacts'
$folder = Join-Path $artifacts 'firefox'

if (-not $LintOnly -and (-not $env:WEB_EXT_API_KEY -or -not $env:WEB_EXT_API_SECRET)) {
    throw 'Set WEB_EXT_API_KEY and WEB_EXT_API_SECRET first. Without them only -LintOnly works.'
}

& (Join-Path $PSScriptRoot 'build-firefox-extension.ps1')

if ($LintOnly) {
    npx.cmd --yes $webExt lint --source-dir $folder
}
elseif ($Channel -eq 'listed') {
    # A person may look at it, which can take days, so this does not wait. The metadata holds the text of the store
    # and the notes for the reviewer.
    npx.cmd --yes $webExt sign --channel=listed --source-dir $folder --artifacts-dir $artifacts `
        --amo-metadata (Join-Path $root 'store\amo-metadata.json') --approval-timeout 0
}
else {
    npx.cmd --yes $webExt sign --channel=unlisted --source-dir $folder --artifacts-dir $artifacts
}

if ($LASTEXITCODE -ne 0) {
    throw "web-ext failed: $LASTEXITCODE"
}
