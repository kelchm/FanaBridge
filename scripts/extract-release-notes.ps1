<#
.SYNOPSIS
    Extracts the release-notes section for a tag from CHANGELOG.md.

.DESCRIPTION
    Finds the `## <Tag>` section in CHANGELOG.md, rewrites relative repository
    links to GitHub blob URLs when -Repository is provided, appends a compare
    link against the immediately preceding `## v...` section if present, and
    writes UTF-8 (no BOM) output to -OutputPath.

    If no matching section exists (or the section is empty), no output file is
    written so callers can fall back to `gh release create --generate-notes`.

.PARAMETER Tag
    Release tag to extract, e.g. `v0.8.1`.

.PARAMETER OutputPath
    File path to write extracted Markdown release notes to.

.PARAMETER ChangelogPath
    Path to CHANGELOG.md. Defaults to `CHANGELOG.md` at the repository root.

.PARAMETER Repository
    Optional GitHub `owner/repo` (e.g. `kelchm/FanaBridge`). When set, rewrites
    relative Markdown links to `https://github.com/<repo>/blob/<tag>/...` and
    appends a `**Full Changelog**` compare link against the previous release tag.
#>
param(
    [Parameter(Mandatory)]
    [string]$Tag,

    [Parameter(Mandatory)]
    [string]$OutputPath,

    [string]$ChangelogPath = '',

    [string]$Repository = ''
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($ChangelogPath)) {
    $ChangelogPath = Join-Path $RepoRoot 'CHANGELOG.md'
}

$OutputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if (Test-Path -LiteralPath $OutputPath) {
    Remove-Item -LiteralPath $OutputPath -Force
}

$ChangelogPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ChangelogPath)
if (-not (Test-Path -LiteralPath $ChangelogPath)) {
    Write-Host "No changelog found at $ChangelogPath — falling back to generated notes."
    exit 0
}

$utf8NoBom = [Text.UTF8Encoding]::new($false)
$lines = [IO.File]::ReadAllLines($ChangelogPath, $utf8NoBom)

$escapedTag = [regex]::Escape($Tag)
$targetPattern = "^##\s+$escapedTag(?:\s|$)"
$sectionLines = [System.Collections.Generic.List[string]]::new()
$inSection = $false
$found = $false
$previousTag = ''

foreach ($line in $lines) {
    if (-not $inSection) {
        if ($line -match $targetPattern) {
            $inSection = $true
            $found = $true
        }
        continue
    }

    if ($line -match '^##\s+(\S+)') {
        $nextHeading = $Matches[1]
        if ($nextHeading -match '^v[0-9]') {
            $previousTag = $nextHeading
        }
        break
    }

    $sectionLines.Add($line)
}

if (-not $found) {
    Write-Host "No CHANGELOG.md section found for '$Tag' — falling back to generated notes."
    exit 0
}

$body = ($sectionLines -join "`n").Trim()
if ([string]::IsNullOrWhiteSpace($body)) {
    Write-Host "CHANGELOG.md section for '$Tag' is empty — falling back to generated notes."
    exit 0
}

if (-not [string]::IsNullOrWhiteSpace($Repository)) {
    $body = [regex]::Replace(
        $body,
        '\[([^\]]+)\]\((?![A-Za-z][A-Za-z0-9+.-]*:|//|#|/)([^)\s]+)\)',
        {
            param($m)
            $label = $m.Groups[1].Value
            $rel = $m.Groups[2].Value -replace '^\./', ''
            "[$label](https://github.com/$Repository/blob/$Tag/$rel)"
        })

    if (-not [string]::IsNullOrWhiteSpace($previousTag)) {
        $body += "`n`n**Full Changelog**: https://github.com/$Repository/compare/$previousTag...$Tag"
    }
}

$outDir = Split-Path $OutputPath -Parent
if (-not [string]::IsNullOrWhiteSpace($outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}

[IO.File]::WriteAllText($OutputPath, $body + "`n", $utf8NoBom)
Write-Host "Extracted release notes for $Tag -> $OutputPath ($($body.Length) chars)"
