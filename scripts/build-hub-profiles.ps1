<#
.SYNOPSIS
    Writes the built-in profile for every hub + button module pair.

.DESCRIPTION
    A button module brings the same LEDs and display to every hub it fits, so
    a pair's profile is put together from two parts in
    src/FanaBridge.Core/Resources/ProfileParts:

      modules/<module>.json  what the module brings: names, display, LEDs
      hubs/<hub>.json        the hub's names and the modules it takes, each
                             marked "verified": false until someone has run
                             that pair on hardware

    For each pair a hub lists, this writes Resources/Profiles/<hub>_<module>.json.
    Those files are checked in, and CI runs this with -Check.

    To give one pair a profile of its own, mark its entry in the hub's list
    "handWritten": true and write <hub>_<module>.json by hand. This then
    leaves that file alone and only checks that it exists.

.PARAMETER Check
    Write nothing. Fail if a file is missing or differs from what would be written.

.EXAMPLE
    .\build-hub-profiles.ps1

.EXAMPLE
    .\build-hub-profiles.ps1 -Check
#>
param([switch]$Check)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$Resources = Join-Path (Split-Path $PSScriptRoot -Parent) 'src\FanaBridge.Core\Resources'
$PartsDir = Join-Path $Resources 'ProfileParts'
$ProfilesDir = Join-Path $Resources 'Profiles'
$Utf8 = New-Object System.Text.UTF8Encoding $false

# The values wheel-profile.schema.json allows.
$Displays = 'none', 'basic', 'itm'
$ColorFormats = 'rgb565', 'rgb555'
$ItmDeviceIds = 1, 3, 4
$Channels = 'revRgb', 'flagRgb', 'buttonRgb', 'buttonAuxIntensity',
    'legacyRevOnOff', 'legacyRevStripe', 'legacyRev3Bit', 'legacyFlag3Bit'
$Roles = 'rev', 'flag', 'button', 'encoder', 'indicator'

# Checks an object's fields and their types. Nothing is converted: a value of
# the wrong type is an error, never a quietly different profile.
#   Fields: name -> 'string' | 'int' | 'bool' | 'array' | a list of allowed values
function Assert-Fields($Object, [string]$Where, [hashtable]$Fields, [string[]]$Optional = @()) {
    if ($Object -isnot [pscustomobject]) { throw "$Where must be an object." }
    $present = @($Object.PSObject.Properties | ForEach-Object { $_.Name })
    foreach ($name in $present) {
        # A hashtable finds keys whatever their case; "Verified" is not "verified".
        if (@($Fields.Keys) -cnotcontains $name) { throw "$Where has an unknown field `"$name`"." }
    }
    foreach ($name in $Fields.Keys) {
        if ($present -cnotcontains $name) {
            if ($Optional -contains $name) { continue }
            throw "$Where has no `"$name`"."
        }
        $value = $Object.PSObject.Properties[$name].Value
        $rule = $Fields[$name]
        $ok = if ($rule -is [array]) {
            # -contains would convert: "0x1" is not the number 1.
            $wanted = if ($rule[0] -is [string]) { $value -is [string] } else { $value -is [int] -or $value -is [long] }
            $wanted -and $rule -ccontains $value
        } else {
            switch ($rule) {
                'string' { $value -is [string] -and $value.Trim().Length -gt 0 -and $value -notmatch '[\x00-\x1F]' }
                'int'    { ($value -is [int] -or $value -is [long]) -and $value -ge 0 }
                'bool'   { $value -is [bool] }
                'array'  { $value -is [array] }
            }
        }
        if (-not $ok) {
            $expected = if ($rule -is [array]) { "one of: $($rule -join ', ')" } else { "a valid $rule" }
            throw "$Where`: `"$name`" must be $expected."
        }
    }
}

function Read-Part([string]$Path) {
    $text = [IO.File]::ReadAllText($Path, $Utf8)
    if ($text -notmatch '^\s*\{') { throw "$Path must hold one JSON object." }
    return $text | ConvertFrom-Json
}

function Assert-Code($Part, [string]$Path) {
    $property = $Part.PSObject.Properties['code']
    if (-not $property -or $property.Value -isnot [string] -or $property.Value -cnotmatch '^[A-Z0-9]+$') {
        throw "$Path`: `"code`" must be capital letters and digits."
    }
    if ($property.Value -cne [IO.Path]::GetFileNameWithoutExtension($Path)) {
        throw "$Path must be named after its code, `"$($property.Value)`"."
    }
}

function Format-String([string]$Value) {
    return '"' + $Value.Replace('\', '\\').Replace('"', '\"') + '"'
}

# One LED per line, columns aligned, as the hand-written profiles are.
function Format-Leds($Leds) {
    $columns = 'channel', 'hwIndex', 'role'
    $rows = @(foreach ($led in $Leds) {
        [pscustomobject]@{
            channel = '"channel": ' + (Format-String $led.channel) + ','
            hwIndex = '"hwIndex": ' + $led.hwIndex + ','
            role    = '"role": ' + (Format-String $led.role) + ','
            label   = '"label": ' + (Format-String $led.label)
        }
    })
    $lines = foreach ($row in $rows) {
        $cells = foreach ($column in $columns) {
            $width = ($rows | ForEach-Object { $_.$column.Length } | Measure-Object -Maximum).Maximum
            $row.$column.PadRight($width)
        }
        '    { ' + ($cells -join ' ') + ' ' + $row.label + ' }'
    }
    return $lines -join ",`n"
}

function Test-Field($Object, [string]$Name) {
    return $null -ne $Object.PSObject.Properties[$Name]
}

function Format-Profile($Hub, $Module, $Entry) {
    $lines = @(
        '{'
        '  "$schema": "wheel-profile.schema.json",'
        '  "schemaVersion": 2,'
        '  "id": ' + (Format-String "$($Hub.code)_$($Module.code)") + ','
        '  "name": ' + (Format-String "$($Hub.name) + $($Module.name)") + ','
        '  "shortName": ' + (Format-String "$($Hub.shortName) + $($Module.shortName)") + ','
        '  "match": {'
        '    "wheelType": ' + (Format-String $Hub.code) + ','
        '    "moduleType": ' + (Format-String $Module.code)
        '  },'
        '  "display": ' + (Format-String $Module.display) + ','
    )
    if (Test-Field $Module 'itmDeviceId') { $lines += '  "itmDeviceId": ' + $Module.itmDeviceId + ',' }
    if (Test-Field $Module 'colorFormat') { $lines += '  "colorFormat": ' + (Format-String $Module.colorFormat) + ',' }
    # Verified is what a profile is unless it says otherwise.
    if ((Test-Field $Entry 'verified') -and -not $Entry.verified) { $lines += '  "verified": false,' }
    $lines += '  "leds": ['
    if (@($Module.leds).Count) { $lines += Format-Leds $Module.leds }
    $lines += '  ]'
    $lines += '}'
    return ($lines -join "`n") + "`n"
}

$modules = @{}
foreach ($file in Get-ChildItem (Join-Path $PartsDir 'modules') -Filter '*.json' | Sort-Object Name) {
    $module = Read-Part $file.FullName
    Assert-Code $module $file.FullName
    Assert-Fields $module $file.FullName @{
        code = 'string'; name = 'string'; shortName = 'string'
        display = $Displays; itmDeviceId = $ItmDeviceIds; colorFormat = $ColorFormats; leds = 'array'
    } 'itmDeviceId', 'colorFormat'
    foreach ($led in $module.leds) {
        Assert-Fields $led "$($file.FullName): an LED" @{
            channel = $Channels; hwIndex = 'int'; role = $Roles; label = 'string'
        }
    }
    $modules[$module.code] = $module
}

$stale = @()
$count = 0
foreach ($file in Get-ChildItem (Join-Path $PartsDir 'hubs') -Filter '*.json' | Sort-Object Name) {
    $hub = Read-Part $file.FullName
    Assert-Code $hub $file.FullName
    Assert-Fields $hub $file.FullName @{ code = 'string'; name = 'string'; shortName = 'string'; modules = 'array' }

    $listed = @{}
    foreach ($entry in $hub.modules) {
        Assert-Fields $entry "$($file.FullName): a module entry" @{
            code = 'string'; verified = 'bool'; handWritten = 'bool'
        } 'verified', 'handWritten'
        $code = $entry.code
        if (-not $modules.ContainsKey($code) -or $modules[$code].code -cne $code) {
            throw "$($file.FullName) lists the module `"$code`", which has no file in modules."
        }
        if ($listed.ContainsKey($code)) { throw "$($file.FullName) lists $code twice." }
        $listed[$code] = $true

        $name = "$($hub.code)_$code.json"
        $path = Join-Path $ProfilesDir $name
        $count++

        if ((Test-Field $entry 'handWritten') -and $entry.handWritten) {
            if (-not (Test-Path $path)) { throw "$name is marked hand-written in $($file.Name) but does not exist." }
            continue
        }

        $text = Format-Profile $hub $modules[$code] $entry
        # Line endings aside (a Windows checkout may hold CRLF), every character counts.
        $current = if (Test-Path $path) { [IO.File]::ReadAllText($path, $Utf8).Replace("`r`n", "`n") } else { $null }
        if ([string]::Equals($current, $text, [StringComparison]::Ordinal)) { continue }

        $stale += $name
        if (-not $Check) {
            [IO.File]::WriteAllText($path, $text, $Utf8)
            Write-Host "Wrote $name"
        }
    }
}

if ($Check -and $stale) {
    Write-Host "Out of date: $($stale -join ', ')"
    Write-Host 'Run scripts\build-hub-profiles.ps1 and commit the result.'
    exit 1
}
Write-Host "$count hub + module profiles, $(if ($Check) { 'all' } else { $count - $stale.Count }) up to date."
