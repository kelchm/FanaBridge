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

    To give one pair a profile of its own, take the module out of the hub's
    list and write <hub>_<module>.json by hand.

.PARAMETER Check
    Write nothing. Fail if a file is missing or differs from what would be written.

.EXAMPLE
    .\build-hub-module-profiles.ps1

.EXAMPLE
    .\build-hub-module-profiles.ps1 -Check
#>
param([switch]$Check)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$Resources = Join-Path (Split-Path $PSScriptRoot -Parent) 'src\FanaBridge.Core\Resources'
$PartsDir = Join-Path $Resources 'ProfileParts'
$ProfilesDir = Join-Path $Resources 'Profiles'
$Utf8 = New-Object System.Text.UTF8Encoding $false

function Read-Part([string]$Path, [string[]]$Required, [string[]]$Optional) {
    $part = [IO.File]::ReadAllText($Path, $Utf8) | ConvertFrom-Json
    $names = @($part.PSObject.Properties | ForEach-Object { $_.Name })
    foreach ($name in $Required) {
        if ($names -notcontains $name) { throw "$Path has no `"$name`"." }
    }
    foreach ($name in $names) {
        if (($Required + $Optional) -notcontains $name) { throw "$Path has an unknown field `"$name`"." }
    }
    if ($part.code -ne [IO.Path]::GetFileNameWithoutExtension($Path)) {
        throw "$Path must be named after its code, `"$($part.code)`"."
    }
    return $part
}

function Get-Field($Object, [string]$Name) {
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { return $property.Value }
    return $null
}

function Format-String([string]$Value) {
    if ($Value -match '[\x00-\x1F]') { throw "Control character in `"$Value`"." }
    return '"' + $Value.Replace('\', '\\').Replace('"', '\"') + '"'
}

# One LED per line, columns aligned, as the hand-written profiles are.
function Format-Leds($Leds) {
    $columns = 'channel', 'hwIndex', 'role'
    $rows = foreach ($led in $Leds) {
        $names = @($led.PSObject.Properties | ForEach-Object { $_.Name })
        if (Compare-Object $names ($columns + 'label')) {
            throw "An LED needs exactly channel, hwIndex, role and label; got: $($names -join ', ')."
        }
        [pscustomobject]@{
            channel = '"channel": ' + (Format-String $led.channel) + ','
            hwIndex = '"hwIndex": ' + [int]$led.hwIndex + ','
            role    = '"role": ' + (Format-String $led.role) + ','
            label   = '"label": ' + (Format-String $led.label)
        }
    }
    $lines = foreach ($row in $rows) {
        $cells = foreach ($column in $columns) {
            $width = ($rows | ForEach-Object { $_.$column.Length } | Measure-Object -Maximum).Maximum
            $row.$column.PadRight($width)
        }
        '    { ' + ($cells -join ' ') + ' ' + $row.label + ' }'
    }
    return $lines -join ",`n"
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
    $itmDeviceId = Get-Field $Module 'itmDeviceId'
    if ($null -ne $itmDeviceId) { $lines += '  "itmDeviceId": ' + [int]$itmDeviceId + ',' }
    $colorFormat = Get-Field $Module 'colorFormat'
    if ($null -ne $colorFormat) { $lines += '  "colorFormat": ' + (Format-String $colorFormat) + ',' }
    $verified = Get-Field $Entry 'verified'
    if ($null -ne $verified) {
        if ($verified -isnot [bool]) { throw "$($Hub.code): `"verified`" for $($Module.code) must be true or false." }
        # Verified is what a profile is unless it says otherwise.
        if (-not $verified) { $lines += '  "verified": false,' }
    }
    $lines += '  "leds": ['
    $lines += Format-Leds $Module.leds
    $lines += '  ]'
    $lines += '}'
    return ($lines -join "`n") + "`n"
}

$modules = @{}
foreach ($file in Get-ChildItem (Join-Path $PartsDir 'modules') -Filter '*.json' | Sort-Object Name) {
    $module = Read-Part $file.FullName 'code', 'name', 'shortName', 'display', 'leds' 'itmDeviceId', 'colorFormat'
    $modules[$module.code] = $module
}

$stale = @()
$count = 0
foreach ($file in Get-ChildItem (Join-Path $PartsDir 'hubs') -Filter '*.json' | Sort-Object Name) {
    $hub = Read-Part $file.FullName 'code', 'name', 'shortName', 'modules' @()
    $listed = @{}
    foreach ($entry in $hub.modules) {
        $unknown = @($entry.PSObject.Properties | ForEach-Object { $_.Name }) | Where-Object { 'code', 'verified' -notcontains $_ }
        if ($unknown) { throw "$($file.FullName): unknown field `"$(@($unknown)[0])`" in a module entry." }
        $code = Get-Field $entry 'code'
        if (-not $code -or -not $modules.ContainsKey($code)) {
            throw "$($file.FullName) lists the module `"$code`", which has no file in modules."
        }
        if ($listed.ContainsKey($code)) { throw "$($file.FullName) lists $code twice." }
        $listed[$code] = $true

        $name = "$($hub.code)_$code.json"
        $path = Join-Path $ProfilesDir $name
        $text = Format-Profile $hub $modules[$code] $entry
        $count++

        # Compared without regard to line endings: a Windows checkout may hold CRLF.
        $current = if (Test-Path $path) { [IO.File]::ReadAllText($path, $Utf8).Replace("`r`n", "`n") } else { $null }
        if ($current -ceq $text) { continue }

        $stale += $name
        if (-not $Check) {
            [IO.File]::WriteAllText($path, $text, $Utf8)
            Write-Host "Wrote $name"
        }
    }
}

if ($Check -and $stale) {
    Write-Host "Out of date: $($stale -join ', ')"
    Write-Host 'Run scripts\build-hub-module-profiles.ps1 and commit the result.'
    exit 1
}
Write-Host "$count hub + module profiles, $(if ($Check) { 'all' } else { $count - $stale.Count }) up to date."
