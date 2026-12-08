<#
.SYNOPSIS
    Writes the release manifest that is published beside a release zip.

.DESCRIPTION
    The self-updater reads the manifest before offering a one-click install.
    It is named after the zip (FanaBridge-0.9.0.zip -> FanaBridge-0.9.0.json)
    and holds the oldest SimHub the release supports, from .simhub-min-version.

.PARAMETER ZipPath
    Path to the release zip. The manifest is written next to it.

.EXAMPLE
    .\write-release-manifest.ps1 -ZipPath dist\FanaBridge-0.9.0.zip
#>
param(
    [Parameter(Mandatory)]
    [string]$ZipPath
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path $PSScriptRoot -Parent

$MinimumSimHub = (Get-Content (Join-Path $RepoRoot '.simhub-min-version') -Raw).Trim()
if ($MinimumSimHub -notmatch '^[0-9]{1,9}(\.[0-9]{1,9}){1,2}$') {
    throw "Invalid SimHub version '$MinimumSimHub' in .simhub-min-version."
}

$Zip = (Resolve-Path $ZipPath).Path
$ManifestPath = [IO.Path]::ChangeExtension($Zip, '.json')
$Json = [ordered]@{ minimumSimHubVersion = $MinimumSimHub } | ConvertTo-Json -Compress

# WriteAllText emits no BOM, which the updater's JSON parser would reject.
[IO.File]::WriteAllText($ManifestPath, $Json)
Write-Host "Wrote $ManifestPath : $Json"
