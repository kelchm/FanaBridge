<#
.SYNOPSIS
    Writes the built-in profiles for every hub that has a part file, alone and
    with each button module it takes.

.DESCRIPTION
    A button module brings the same LEDs and display to every hub it fits, so
    a pair's profile is put together from two parts in
    src/FanaBridge.Core/Resources/ProfileParts:

      modules/<module>.json  what the module brings: names, display, LEDs
      hubs/<hub>.json        the hub's names, the display it has with no
                             module, and the modules it takes

    A hub, and each module in its list, is marked "verified": false until
    someone has run it on hardware.

    For each hub this writes Resources/Profiles/<hub>.json, and for each pair
    it lists, <hub>_<module>.json. Those files are checked in, and CI runs
    this with -Check.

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
$HubDisplays = 'none', 'basic'
$DisplayPanels = 'oled', 'segment'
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
                'object' { $value -is [pscustomobject] }
                # A position on the device photo, as a fraction of its width or height.
                'fraction' { ($value -is [double] -or $value -is [decimal] -or $value -is [int] -or $value -is [long]) -and $value -ge 0 -and $value -le 1 }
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
            label   = '"label": ' + (Format-String $led.label) +
                      $(if (Test-Field $led 'defaultColor') { ', "defaultColor": ' + (Format-String $led.defaultColor) } else { '' }) +
                      $(if (Test-Field $led 'fixedColor') { ', "fixedColor": ' + (Format-String $led.fixedColor) } else { '' }) +
                      $(if (Test-Field $led 'editorPosition') { ', "editorPosition": ' + (Format-Position $led.editorPosition) } else { '' })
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

function Format-Position($Position) {
    $parts = foreach ($name in 'x', 'y', 'size', 'height') {
        if (Test-Field $Position $name) { '"' + $name + '": ' + (Format-Fraction $Position.$name) }
    }
    return '{ ' + ($parts -join ', ') + ' }'
}

function Format-Fraction($Value) {
    # At least three decimals, for aligned columns, and every digit the part gives.
    return ([double]$Value).ToString('0.000##############', [Globalization.CultureInfo]::InvariantCulture)
}

function Test-Field($Object, [string]$Name) {
    return $null -ne $Object.PSObject.Properties[$Name]
}

# Verified is what a profile is unless its part says otherwise.
function Test-Unverified($Object) {
    return (Test-Field $Object 'verified') -and -not $Object.verified
}

# The profile for a hub with $Module, or for the hub alone when $Module is $null.
function Format-Profile($Hub, $Module, [bool]$Unverified) {
    $id = $Hub.code
    $name = $Hub.name
    $shortName = $Hub.shortName
    if ($Module) {
        $id += "_$($Module.code)"
        $name += " + $($Module.name)"
        $shortName += " + $($Module.shortName)"
    }
    $lines = @(
        '{'
        '  "$schema": "wheel-profile.schema.json",'
        '  "schemaVersion": 2,'
        '  "id": ' + (Format-String $id) + ','
        '  "name": ' + (Format-String $name) + ','
        '  "shortName": ' + (Format-String $shortName) + ','
        '  "match": {'
    )
    if ($Module) {
        $lines += '    "wheelType": ' + (Format-String $Hub.code) + ','
        $lines += '    "moduleType": ' + (Format-String $Module.code)
    } else {
        $lines += '    "wheelType": ' + (Format-String $Hub.code)
    }
    $lines += '  },'
    # With a module fitted, the display and LEDs are the module's.
    $source = if ($Module) { $Module } else { $Hub }
    $lines += '  "display": ' + (Format-String $source.display) + ','
    if (Test-Field $source 'displayPanel') { $lines += '  "displayPanel": ' + (Format-String $source.displayPanel) + ',' }
    if (Test-Field $source 'itmDeviceId') { $lines += '  "itmDeviceId": ' + $source.itmDeviceId + ',' }
    if (Test-Field $source 'colorFormat') { $lines += '  "colorFormat": ' + (Format-String $source.colorFormat) + ',' }
    if ($Unverified) { $lines += '  "verified": false,' }
    if ($Module) {
        $lines += '  "leds": ['
        $lines += Format-Leds $Module.leds
        $lines += '  ]'
    } else {
        $lines += '  "leds": []'
    }
    $lines += '}'
    return ($lines -join "`n") + "`n"
}

$stale = @()
$count = 0

# Writes one profile, or with -Check only notes that it is out of date.
function Update-Profile([string]$Name, [string]$Text) {
    $script:count++
    $path = Join-Path $ProfilesDir $Name
    # Line endings aside (a Windows checkout may hold CRLF), every character counts.
    $current = if (Test-Path $path) { [IO.File]::ReadAllText($path, $Utf8).Replace("`r`n", "`n") } else { $null }
    if ([string]::Equals($current, $Text, [StringComparison]::Ordinal)) { return }

    $script:stale += $Name
    if (-not $Check) {
        [IO.File]::WriteAllText($path, $Text, $Utf8)
        Write-Host "Wrote $Name"
    }
}

$modules = @{}
foreach ($file in Get-ChildItem (Join-Path $PartsDir 'modules') -Filter '*.json' | Sort-Object Name) {
    $module = Read-Part $file.FullName
    Assert-Code $module $file.FullName
    Assert-Fields $module $file.FullName @{
        code = 'string'; name = 'string'; shortName = 'string'
        display = $Displays; displayPanel = $DisplayPanels; itmDeviceId = $ItmDeviceIds; colorFormat = $ColorFormats; leds = 'array'
    } 'displayPanel', 'itmDeviceId', 'colorFormat'
    if ((Test-Field $module 'displayPanel') -and $module.display -cne 'basic') {
        throw "$($file.FullName): `"displayPanel`" is only valid when `"display`" is `"basic`"."
    }
    if (-not @($module.leds).Count) { throw "$($file.FullName) has no LEDs." }
    foreach ($led in $module.leds) {
        Assert-Fields $led "$($file.FullName): an LED" @{
            channel = $Channels; hwIndex = 'int'; role = $Roles; label = 'string'
            defaultColor = 'string'; fixedColor = 'string'; editorPosition = 'object'
        } 'defaultColor', 'fixedColor', 'editorPosition'
        if (Test-Field $led 'editorPosition') {
            Assert-Fields $led.editorPosition "$($file.FullName): an LED's `"editorPosition`"" @{
                x = 'fraction'; y = 'fraction'; size = 'fraction'; height = 'fraction'
            } 'size', 'height'
            # A marker needs a size to be seen.
            foreach ($name in 'size', 'height') {
                if ((Test-Field $led.editorPosition $name) -and $led.editorPosition.$name -le 0) {
                    throw "$($file.FullName): an LED's `"editorPosition`" `"$name`" must be more than 0."
                }
            }
        }
        foreach ($name in 'defaultColor', 'fixedColor') {
            if ((Test-Field $led $name) -and $led.$name -cnotmatch '^#[0-9A-Fa-f]{6}$') {
                throw "$($file.FullName): an LED's `"$name`" must be `"#RRGGBB`"."
            }
        }
        # A brightness-only LED's color can't be set, only described.
        if ((Test-Field $led 'defaultColor') -and $led.channel -ceq 'buttonAuxIntensity') {
            throw "$($file.FullName): a buttonAuxIntensity LED takes `"fixedColor`", not `"defaultColor`"."
        }
        if ((Test-Field $led 'defaultColor') -and $led.channel -cne 'buttonRgb') {
            throw "$($file.FullName): only a buttonRgb LED takes `"defaultColor`"."
        }
        if ((Test-Field $led 'fixedColor') -and $led.channel -cne 'buttonAuxIntensity') {
            throw "$($file.FullName): only a buttonAuxIntensity LED takes `"fixedColor`"."
        }
    }
    $modules[$module.code] = $module
}

foreach ($file in Get-ChildItem (Join-Path $PartsDir 'hubs') -Filter '*.json' | Sort-Object Name) {
    $hub = Read-Part $file.FullName
    Assert-Code $hub $file.FullName
    Assert-Fields $hub $file.FullName @{
        code = 'string'; name = 'string'; shortName = 'string'
        display = $HubDisplays; displayPanel = $DisplayPanels; verified = 'bool'; modules = 'array'
    } 'displayPanel', 'verified'
    if ((Test-Field $hub 'displayPanel') -and $hub.display -cne 'basic') {
        throw "$($file.FullName): `"displayPanel`" is only valid when `"display`" is `"basic`"."
    }
    Update-Profile "$($hub.code).json" (Format-Profile $hub $null (Test-Unverified $hub))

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
        if ((Test-Field $entry 'handWritten') -and $entry.handWritten) {
            if (-not (Test-Path (Join-Path $ProfilesDir $name))) {
                throw "$name is marked hand-written in $($file.Name) but does not exist."
            }
            $count++
            continue
        }

        Update-Profile $name (Format-Profile $hub $modules[$code] (Test-Unverified $entry))
    }
}

if ($Check -and $stale) {
    Write-Host "Out of date: $($stale -join ', ')"
    Write-Host 'Run scripts\build-hub-profiles.ps1 and commit the result.'
    exit 1
}
Write-Host "$count hub profiles, $(if ($Check) { 'all' } else { $count - $stale.Count }) up to date."
