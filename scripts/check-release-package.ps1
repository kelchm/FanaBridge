# Run under Windows PowerShell after building the solution. The test output
# has the updater and the same Newtonsoft.Json that SimHub supplies.
param(
    [Parameter(Mandatory)]
    [string]$ZipPath,
    [string]$Configuration = 'Release',
    [string]$VersionSuffix = ''
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path $PSScriptRoot -Parent
Add-Type -AssemblyName System.IO.Compression.FileSystem
[void][Reflection.Assembly]::LoadFrom("$Root\tests\FanaBridge.Tests\bin\$Configuration\net48\FanaBridge.Updater.dll")

$Zip = Get-Item -LiteralPath $ZipPath
$Suffix = if ($VersionSuffix) { "-$VersionSuffix" } else { '' }
if ($Zip.Name -cnotmatch "^FanaBridge-([0-9]+\.[0-9]+\.[0-9]+)$([regex]::Escape($Suffix))\.zip$") {
    throw "Expected FanaBridge-<major.minor.patch>$Suffix.zip, got '$($Zip.Name)'."
}
$Version = $Matches[1]

$Manifest = [IO.Path]::ChangeExtension($Zip.FullName, '.json')
if (!(Test-Path -LiteralPath $Manifest)) { throw "Missing release manifest '$Manifest'." }
$Json = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($Manifest))
$Minimum = $Reason = $null
if (![FanaBridge.Updater.ReleaseManifest]::TryParse($Json, [ref]$Minimum, [ref]$Reason)) {
    throw "Invalid release manifest: $Reason"
}
$Expected = (Get-Content "$Root\.simhub-min-version" -Raw).Trim()
if ($Minimum -ne $Expected) {
    throw "Manifest minimumSimHubVersion '$Minimum' does not match .simhub-min-version '$Expected'."
}

# Installed updaters keep these limits even if a future build raises them.
# They silently ignore unknown paths, so check the full contents too.
$Logos = Get-ChildItem "$Root\src\FanaBridge\Resources\DeviceLogos\*.png"
$Allowed = @('FanaBridge.dll', 'DevicesLogos/') + ($Logos | ForEach-Object { "DevicesLogos/$($_.Name)" })
$Archive = [IO.Compression.ZipFile]::OpenRead($Zip.FullName)
try {
    if ($Archive.Entries.Count -gt 512) { throw 'Package exceeds 512 entries.' }
    $Total = 0
    foreach ($Entry in $Archive.Entries) {
        if ($Entry.FullName -cnotin $Allowed) { throw "Unexpected package entry '$($Entry.FullName)'." }
        if ($Entry.Length -gt 20MB) { throw "Entry '$($Entry.FullName)' exceeds 20 MiB." }
        $Total += $Entry.Length
    }
    if ($Total -gt 50MB) { throw 'Package exceeds 50 MiB extracted.' }
} finally { $Archive.Dispose() }

$Stage = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
try {
    $Files = [FanaBridge.Updater.UpdatePackage]::ExtractToStaging([IO.File]::ReadAllBytes($Zip.FullName), $Stage)
    $Info = (Get-Item "$Stage\FanaBridge.dll").VersionInfo
    if ($Info.ProductVersion -cne "$Version$Suffix") {
        throw "DLL ProductVersion '$($Info.ProductVersion)' does not match '$Version$Suffix'."
    }
    $FileVersion = $Info.FileVersion -as [version]
    if (!$FileVersion -or $FileVersion.Build -lt 0 -or $FileVersion.ToString(3) -ne $Version) {
        throw "DLL FileVersion '$($Info.FileVersion)' does not match '$Version'."
    }

    foreach ($Logo in $Logos) {
        $Path = "DevicesLogos\$($Logo.Name)"
        if ($Path -cnotin $Files) { throw "Missing logo '$Path'." }
        # Without ImageMagick the local build copies the originals unchanged.
        if ((Get-FileHash "$Stage\$Path").Hash -eq (Get-FileHash $Logo.FullName).Hash) {
            throw "Unprocessed logo '$Path'. Check ImageMagick on the build runner."
        }
    }
    Write-Host "Checked $($Zip.Name): DLL, $($Logos.Count) logos and manifest (SimHub $Minimum)."
} finally {
    if (Test-Path -LiteralPath $Stage) { Remove-Item -LiteralPath $Stage -Recurse -Force }
}
