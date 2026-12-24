<#
.SYNOPSIS
    Runs a staged SimHub with a built FanaBridge.dll in it, and checks from outside
    that the plugin starts, survives a game change, and saves a device intact on exit.
.DESCRIPTION
    CI only: it opens SimHub's window and would take over connected hardware. It
    checks files and FanaBridge's own log lines, never SimHub's wording or UI.
#>
param(
    [Parameter(Mandatory)] [string] $SimHubDir,
    [Parameter(Mandatory)] [string] $PluginDll,
    [Parameter(Mandatory)] [string] $OutputDir
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'Only runs in GitHub Actions: it would take over a real SimHub.' }

# A copy, so nothing this writes ends up in the cached install.
$Work = Join-Path $env:RUNNER_TEMP 'simhub-host'
Copy-Item $SimHubDir $Work -Recurse
Copy-Item $PluginDll "$Work\FanaBridge.dll"
$Exe = "$Work\SimHubWPF.exe"
$Log = "$Work\Logs\SimHub.txt"
$Device = "$Work\PluginsData\Common\Devices\11111111-2222-4333-8444-555555555555\settings.json"
$Failures = [Collections.Generic.List[string]]::new()

function Write-Json($Path, $Value) {
    New-Item (Split-Path $Path) -ItemType Directory -Force | Out-Null
    [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 12))
}
function Read-Log {
    if (-not (Test-Path $Log)) { return '' }
    $Stream = [IO.File]::Open($Log, 'Open', 'Read', 'ReadWrite')   # SimHub has it open
    try { return [IO.StreamReader]::new($Stream).ReadToEnd() } finally { $Stream.Dispose() }
}
function Wait-Until($What, $Seconds, [scriptblock] $Condition) {
    $Clock = [Diagnostics.Stopwatch]::StartNew()
    while ($Clock.Elapsed.TotalSeconds -lt $Seconds) {
        if (& $Condition) { Write-Host ('PASS  {0} ({1:n0}s)' -f $What, $Clock.Elapsed.TotalSeconds); return $true }
        Start-Sleep -Milliseconds 500
    }
    Write-Host "FAIL  $What (gave up after ${Seconds}s)"; $Failures.Add($What); return $false
}
function Count-Log($Pattern) { [regex]::Matches((Read-Log), $Pattern).Count }

# What a user who has been through SimHub's setup has: no first-run dialogs, FanaBridge
# enabled in the list SimHub installs with, and one device with an LED profile.
$Enabled = "$Work\PluginsData\PluginsActivation.json"
Write-Json $Enabled @(@(Get-Content $Enabled -Raw | ConvertFrom-Json) + @{ ClassName = 'FanaBridge.FanatecPlugin'; IsEnabled = $true })
Write-Json "$Work\PluginsData\GlobalSimhubSettings.json" @{
    InitialSetupDone = $true; InitialGameSetupDone = $true; CheckForNewVersionsAtStartup = $false }
Write-Json "$Work\PluginsData\Common\FanatecPlugin.FanaBridgeSettings.json" @{ EnableUpdateCheck = $false }
Write-Json "$Work\PluginsData\Common\Devices\index.json" @{
    Instances = @(@{ InstanceId = '11111111-2222-4333-8444-555555555555'; DeviceTypeName = 'Smoke test wheel' }) }
$ProfileId = '5b0f6c1e-0d0b-4a57-9a53-1f1f6a3f2c11'
Write-Json $Device @{
    InstanceId = '11111111-2222-4333-8444-555555555555'; DeviceTypeID = 'Fanatec_GTSWX'; Enabled = $true
    Settings = @{
        wheelType = 'GTSWX'
        ledModuleSettings = @{ ButtonsBrightness = 65.0 }
        buttons = @{ activeProfileId = $ProfileId; Profiles = @(
            @{ Name = 'My profile'; ProfileId = $ProfileId; LedContainers = @(
                @{ ContainerType = 'StaticColor'; StartPosition = 1; LedCount = 2; Color = 'Lime'; IsEnabled = $true }) }) }
        fromANewerFanaBridge = 'kept'
    }
}
$Seeded = Get-Content $Device -Raw

$SimHub = $null
try {
    $SimHub = Start-Process $Exe -WorkingDirectory $Work -PassThru
    if (Wait-Until 'FanaBridge starts in SimHub' 150 { (Count-Log 'FanaBridge: Init complete') -ge 1 }) {
        Start-Sleep 5

        # SimHub restarts its plugin manager on a game change, in the same process.
        # Two, because asking for the game it is already on does nothing.
        $Before = Count-Log 'FanaBridge: Init complete'
        foreach ($Game in 'AssettoCorsaCompetizione', 'AssettoCorsa') {
            Start-Process $Exe -ArgumentList '-switchgame', $Game -WorkingDirectory $Work
            Start-Sleep 5
        }
        Wait-Until 'FanaBridge starts again after a game change' 60 { (Count-Log 'FanaBridge: Init complete') -gt $Before } | Out-Null

        Start-Process $Exe -ArgumentList '-exit' -WorkingDirectory $Work
        Wait-Until 'SimHub exits when asked' 60 { $SimHub.HasExited } | Out-Null
    }
}
finally {
    New-Item $OutputDir -ItemType Directory -Force | Out-Null
    if ($SimHub -and -not $SimHub.HasExited) {
        # Most likely a message box. The picture says which.
        try {
            Add-Type -AssemblyName System.Windows.Forms, System.Drawing
            $Area = [Windows.Forms.SystemInformation]::VirtualScreen
            $Shot = [Drawing.Bitmap]::new($Area.Width, $Area.Height)
            [Drawing.Graphics]::FromImage($Shot).CopyFromScreen($Area.Location, [Drawing.Point]::Empty, $Area.Size)
            $Shot.Save("$OutputDir\screen.png")
        } catch { Write-Host "No screenshot: $_" }
        Stop-Process $SimHub.Id -Force
    }
    if (Test-Path $Log) { Copy-Item $Log $OutputDir }
    Copy-Item $Device "$OutputDir\device-settings.json"
}

if ($Failures.Count -eq 0) {
    $Text = Get-Content $Device -Raw
    $Saved = $Text | ConvertFrom-Json
    $Buttons = $Saved.Settings.buttons
    $Effects = ($Buttons.Profiles | Where-Object ProfileId -eq $ProfileId).LedContainers
    $Checks = [ordered]@{
        'SimHub saved the device'                     = $Text -ne $Seeded
        'the LED profile and its effect are kept'     = $Buttons.activeProfileId -eq $ProfileId -and
            (@($Effects | ForEach-Object { "$($_.ContainerType) $($_.Color) x$($_.LedCount)" }) -join ', ') -eq 'StaticColor Lime x2'
        'the brightness is kept'                      = $Saved.Settings.ledModuleSettings.ButtonsBrightness -eq 65
        'settings from a newer FanaBridge are kept'   = $Saved.Settings.fromANewerFanaBridge -eq 'kept'
        'the device is still switched on'             = $Saved.Enabled -eq $true
        'FanaBridge shut down cleanly'                = (Count-Log 'FanaBridge: FinalizePlugin') -ge 1
        'nothing about FanaBridge was logged as an error' = (Count-Log '(?m)^.*\b(ERROR|FATAL)\b.*(FanaBridge|Fanatec).*$') -eq 0
    }
    foreach ($Check in $Checks.GetEnumerator()) {
        Write-Host ('{0}  {1}' -f ($Check.Value ? 'PASS' : 'FAIL'), $Check.Key)
        if (-not $Check.Value) { $Failures.Add($Check.Key) }
    }
}
foreach ($Failure in $Failures) { Write-Host "::warning title=SimHub host::$Failure" }
exit [Math]::Min($Failures.Count, 1)
