<#
.SYNOPSIS
    Builds Discord-ready 128x128 custom emoji PNGs for FanaBridge wheels and capabilities.

.DESCRIPTION
    Generates 128x128 transparent PNGs (< 256 KB each, suitable for Discord Server Settings -> Emoji)
    from four sources:
      1. Device logo cutouts in src/FanaBridge/Resources/DeviceLogos/*.png
         (adds a subtle light outer rim so dark carbon wheels stay legible on Discord dark mode,
          then trims and fits edge-to-edge into 128x128)
      2. Custom vector icons in assets/discord/emojis/*.svg
      3. FanaBridge's own logo in docs/images/fanabridge.png
      4. SimHub's application icon from the local SimHub install (<SimHubDir>/Web/favicons/ms-icon-310x310.png),
         if present (keeps third-party SimHub branding out of the repository)

    Writes generated PNGs to dist/discord-emojis/ by default (gitignored).
    Pass -Preview to also generate Discord dark-mode preview contact sheets in dist/discord-emojis/preview/.

    Requires ImageMagick 7+ (magick) on PATH.

.PARAMETER OutputDir
    Destination folder for generated emoji PNGs. Defaults to <repo>/dist/discord-emojis.

.PARAMETER SimHubDir
    Local SimHub installation directory used to source the SimHub icon. Defaults to C:\Program Files (x86)\SimHub.

.PARAMETER Preview
    Also generate Discord dark-mode preview sheets (forum tag bar and all wheels) in <OutputDir>/preview/.

.EXAMPLE
    .\scripts\build-discord-emojis.ps1

.EXAMPLE
    .\scripts\build-discord-emojis.ps1 -Preview
#>
[CmdletBinding()]
param(
    [string]$OutputDir,
    [string]$SimHubDir = 'C:\Program Files (x86)\SimHub',
    [switch]$Preview
)

$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path $PSScriptRoot -Parent
$DeviceLogosDir = Join-Path $RepoRoot 'src\FanaBridge\Resources\DeviceLogos'
$SvgSourceDir = Join-Path $RepoRoot 'assets\discord\emojis'
if (-not $OutputDir) {
    $OutputDir = Join-Path $RepoRoot 'dist\discord-emojis'
}

# Verify ImageMagick is available
if (-not (Get-Command magick -ErrorAction SilentlyContinue)) {
    Write-Error "ImageMagick (magick) not found on PATH. Install from https://imagemagick.org"
    exit 1
}

# Clean and recreate output folder
if (Test-Path $OutputDir) { Remove-Item $OutputDir -Recurse -Force }
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

# Friendly Discord emoji names for known device logos (falls back to wheel_<lowercased_code>)
$WheelEmojiNames = @{
    'Fanatec_CSSWFORMV2'  = 'wheel_formula_v25'
    'Fanatec_CSSWFORMV3'  = 'wheel_formula_v3'
    'Fanatec_CSSWF1ESV2'  = 'wheel_f1_esports_v2'
    'Fanatec_CSSWFORM'    = 'wheel_formula_carbon'
    'Fanatec_Module_PBME' = 'module_pbme'
    'Fanatec_Module_PBMR' = 'module_pbmr'
    'Fanatec_PHUB'        = 'hub_podium'
    'Fanatec_CSUHV2'      = 'hub_universal_v2'
    'Fanatec_CSLSWUH'     = 'hub_csl_universal'
    'Fanatec_CSSWUH'      = 'hub_universal'
    'Fanatec_CSSWUHX'     = 'hub_universal_xbox_one'
    'Fanatec_PSWBMW'      = 'wheel_bmw_m4_gt3'
    'Fanatec_PSWBENT'     = 'wheel_bentley_gt3'
    'Fanatec_GTSWX'       = 'wheel_gt_extreme'
    'Fanatec_GTSWPRO'     = 'wheel_gt_pro'
    'Fanatec_CSSWBMWV2'   = 'wheel_bmw_m3_gt2_v2'
    'Fanatec_CSSWBMW'     = 'wheel_bmw_m3_gt2'
    'Fanatec_CSSWRS'      = 'wheel_clubsport_rs'
    'Fanatec_CSSWPORSCHE' = 'wheel_porsche_918'
    'Fanatec_CSLESWWRC'   = 'wheel_wrc'
    'Fanatec_CSLESWP1X'   = 'wheel_p1_xbox'
    'Fanatec_CSLESWP1PS4' = 'wheel_p1_ps4'
    'Fanatec_CSLESWMCLV2' = 'wheel_mclaren_gt3_v2'
    'Fanatec_CSLESWMCL'   = 'wheel_mclaren_gt3_v1'
    'Fanatec_CSLSWGT3'    = 'wheel_csl_gt3'
    'Fanatec_CSSWPVGT'    = 'wheel_porsche_vgt'
}

$MaxDiscordBytes = 256 * 1024
$Generated = [System.Collections.Generic.List[PSCustomObject]]::new()

# 1. Process wheel cutouts from DeviceLogos
$LogoFiles = Get-ChildItem -Path $DeviceLogosDir -Filter '*.png' -File -ErrorAction SilentlyContinue | Sort-Object Name
foreach ($Src in $LogoFiles) {
    $Stem = [System.IO.Path]::GetFileNameWithoutExtension($Src.Name)
    $EmojiName = if ($WheelEmojiNames.ContainsKey($Stem)) {
        $WheelEmojiNames[$Stem]
    } elseif ($Stem -match '^Fanatec_Module_') {
        $Clean = ($Stem -replace '^Fanatec_Module_', '' -replace '[^a-zA-Z0-9]+', '_').ToLowerInvariant().Trim('_')
        "module_$Clean"
    } else {
        $Clean = ($Stem -replace '^Fanatec_', '' -replace '[^a-zA-Z0-9]+', '_').ToLowerInvariant().Trim('_')
        "wheel_$Clean"
    }

    $Dest = Join-Path $OutputDir "$EmojiName.png"

    # Render rim at 2x (256px) for crispness, trim to exact alpha bounds, then fit edge-to-edge in 128x128
    & magick $Src.FullName -trim +repage -resize 244x244 -modulate 110,115,100 -unsharp 0x1.0+0.6+0.02 `
        -background none -gravity center -extent 260x260 `
        '(' +clone -alpha extract -morphology Dilate Disk:5 -blur 0x1.6 -evaluate multiply 0.72 -background '#E8ECF2' -alpha shape ')' `
        +swap -compose over -composite `
        -trim +repage -resize 128x128 -background none -gravity center -extent 128x128 `
        -strip "PNG32:$Dest"
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to build wheel emoji from $($Src.Name)"
        exit 1
    }

    $Bytes = (Get-Item $Dest).Length
    if ($Bytes -gt $MaxDiscordBytes) {
        Write-Warning "$EmojiName.png exceeds Discord's 256 KB limit ($([math]::Round($Bytes / 1KB, 1)) KB)"
    }

    $Generated.Add([PSCustomObject]@{ Name = $EmojiName; Kind = 'wheel'; Path = $Dest; SizeKB = [math]::Round($Bytes / 1KB, 1) })
    Write-Host "  :$EmojiName`: ($([math]::Round($Bytes / 1KB, 1)) KB) <- $($Src.Name)" -ForegroundColor DarkGray
}

# 2. Render custom SVG emojis from assets/discord/emojis
$SvgFiles = Get-ChildItem -Path $SvgSourceDir -Filter '*.svg' -File -ErrorAction SilentlyContinue | Sort-Object Name
foreach ($Src in $SvgFiles) {
    $EmojiName = [System.IO.Path]::GetFileNameWithoutExtension($Src.Name)
    $Dest = Join-Path $OutputDir "$EmojiName.png"

    & magick -background none $Src.FullName -trim +repage -resize 128x128 `
        -background none -gravity center -extent 128x128 `
        -strip "PNG32:$Dest"
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to render SVG emoji $($Src.Name)"
        exit 1
    }

    $Bytes = (Get-Item $Dest).Length
    if ($Bytes -gt $MaxDiscordBytes) {
        Write-Warning "$EmojiName.png exceeds Discord's 256 KB limit ($([math]::Round($Bytes / 1KB, 1)) KB)"
    }

    $Generated.Add([PSCustomObject]@{ Name = $EmojiName; Kind = 'svg'; Path = $Dest; SizeKB = [math]::Round($Bytes / 1KB, 1) })
    Write-Host "  :$EmojiName`: ($([math]::Round($Bytes / 1KB, 1)) KB) <- $($Src.Name)" -ForegroundColor DarkGray
}

# 3. Build FanaBridge logo emoji from docs/images/fanabridge.png
# Fill interior cutouts (FB, bridge, bolt holes) via exterior floodfill and add a crisp dark perimeter outline
# so the white mark stays legible on both Discord Dark and Discord Light themes.
$FanaBridgeLogoSrc = Join-Path $RepoRoot 'docs\images\fanabridge.png'
if (Test-Path $FanaBridgeLogoSrc) {
    $Dest = Join-Path $OutputDir 'fanabridge.png'
    & magick $FanaBridgeLogoSrc -trim +repage -resize 236x236 -background none -gravity center -extent 256x256 `
        '(' +clone -alpha extract -threshold 25% `
            -fill '#808080' -draw 'color 0,0 floodfill' `
            -fill white +opaque '#808080' -fill black -opaque '#808080' `
            -morphology Dilate 'Disk:5.5' -blur 0x0.6 `
            -background '#111318' -alpha shape ')' `
        +swap -compose over -composite `
        -trim +repage -resize 128x128 -background none -gravity center -extent 128x128 `
        -strip "PNG32:$Dest"
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to build FanaBridge emoji from $FanaBridgeLogoSrc"
        exit 1
    }

    $Bytes = (Get-Item $Dest).Length
    if ($Bytes -gt $MaxDiscordBytes) {
        Write-Warning "fanabridge.png exceeds Discord's 256 KB limit ($([math]::Round($Bytes / 1KB, 1)) KB)"
    }

    $Generated.Add([PSCustomObject]@{ Name = 'fanabridge'; Kind = 'brand'; Path = $Dest; SizeKB = [math]::Round($Bytes / 1KB, 1) })
    Write-Host "  :fanabridge: ($([math]::Round($Bytes / 1KB, 1)) KB) <- docs\images\fanabridge.png" -ForegroundColor DarkGray
}

# 4. Build SimHub emoji from local SimHub installation (not checked into repo)
$SimHubIconSrc = Join-Path $SimHubDir 'Web\favicons\ms-icon-310x310.png'
if (Test-Path $SimHubIconSrc) {
    $Dest = Join-Path $OutputDir 'simhub.png'
    & magick $SimHubIconSrc -trim +repage -resize 128x128 -unsharp 0x0.6+0.4+0.02 `
        -background none -gravity center -extent 128x128 `
        -strip "PNG32:$Dest"
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to build SimHub emoji from $SimHubIconSrc"
        exit 1
    }

    $Bytes = (Get-Item $Dest).Length
    if ($Bytes -gt $MaxDiscordBytes) {
        Write-Warning "simhub.png exceeds Discord's 256 KB limit ($([math]::Round($Bytes / 1KB, 1)) KB)"
    }

    $Generated.Add([PSCustomObject]@{ Name = 'simhub'; Kind = 'external'; Path = $Dest; SizeKB = [math]::Round($Bytes / 1KB, 1) })
    Write-Host "  :simhub: ($([math]::Round($Bytes / 1KB, 1)) KB) <- $SimHubIconSrc" -ForegroundColor DarkGray
} else {
    Write-Warning "SimHub icon not found at $SimHubIconSrc — skipping :simhub: (pass -SimHubDir to specify install path)"
}

# 5. Optional Discord dark-mode preview contact sheets (placed in preview/ subfolder so OutputDir stays upload-ready)
if ($Preview) {
    $PreviewDir = Join-Path $OutputDir 'preview'
    New-Item -ItemType Directory -Path $PreviewDir -Force | Out-Null

    # 3a. Forum tag bar preview
    $FeaturedTags = @(
        @{ Name = 'led_rgb_rev_flag'; Label = 'RGB Rev + Flag' }
        @{ Name = 'led_basic_rev';    Label = 'Basic / Legacy LEDs' }
        @{ Name = 'wheel_bmw_m4_gt3'; Label = 'BMW M4 GT3' }
        @{ Name = 'module_pbmr';      Label = 'PBMR' }
        @{ Name = 'wheel_gt_extreme'; Label = 'GT Extreme' }
        @{ Name = 'itm_display';      Label = 'ITM Display' }
    ) | Where-Object { Test-Path (Join-Path $OutputDir "$($_.Name).png") }

    if ($FeaturedTags.Count -gt 0) {
        $BarArgs = [System.Collections.Generic.List[string]]::new()
        $BarArgs.AddRange([string[]]@(
            '-size', '940x265', 'xc:#1e1f22',
            '-fill', '#f2f3f5', '-pointsize', '16', '-gravity', 'NorthWest',
            '-annotate', '+22+16', 'Simulated Discord Forum Tag Bar (20px tag pills) + 56px detail view',
            '-fill', '#2b2d31', '-draw', 'roundrectangle 20,48 920,100 10,10'
        ))

        $Px = 30
        foreach ($Tag in $FeaturedTags) {
            $IconPath = Join-Path $OutputDir "$($Tag.Name).png"
            $PillW = [int](44 + $Tag.Label.Length * 7.8)
            $BarArgs.AddRange([string[]]@(
                '-fill', '#383a40', '-draw', "roundrectangle $Px,58 $($Px + $PillW),90 16,16",
                '(', $IconPath, '-resize', '20x20', ')', '-geometry', "+$($Px + 10)+64", '-composite',
                '-fill', '#f2f3f5', '-pointsize', '13', '-annotate', "+$($Px + 34)+67", $Tag.Label
            ))
            $Px += $PillW + 8
        }

        $BarArgs.AddRange([string[]]@('-fill', '#2b2d31', '-draw', 'roundrectangle 20,116 920,245 10,10'))
        for ($i = 0; $i -lt $FeaturedTags.Count; $i++) {
            $Tag = $FeaturedTags[$i]
            $IconPath = Join-Path $OutputDir "$($Tag.Name).png"
            $Cx = 36 + $i * 146
            $BarArgs.AddRange([string[]]@(
                '(', $IconPath, '-resize', '56x56', ')', '-geometry', "+$($Cx + 28)+132", '-composite',
                '-fill', '#f2f3f5', '-pointsize', '12', '-annotate', "+$Cx+198", $Tag.Label,
                '-fill', '#949ba4', '-pointsize', '10', '-annotate', "+$Cx+216", ":$($Tag.Name):"
            ))
        }

        $BarPreviewPath = Join-Path $PreviewDir 'forum_tag_bar.png'
        $BarArgs.Add($BarPreviewPath)
        & magick @BarArgs
        if ($LASTEXITCODE -ne 0) { Write-Error "Failed to build forum tag bar preview"; exit 1 }
    }

    # 3b. Full catalog preview
    $Cols = 3
    $Rows = [math]::Ceiling($Generated.Count / $Cols)
    $CellW = 300
    $CellH = 82
    $Pad = 20
    $HeaderH = 44
    $ImgW = $Cols * $CellW + $Pad * 2
    $ImgH = $Rows * $CellH + $Pad * 2 + $HeaderH

    $AllArgs = [System.Collections.Generic.List[string]]::new()
    $AllArgs.AddRange([string[]]@(
        '-size', "${ImgW}x${ImgH}", 'xc:#1e1f22',
        '-fill', '#f2f3f5', '-pointsize', '18', '-gravity', 'NorthWest',
        '-annotate', '+22+16', "FanaBridge Discord Emojis ($($Generated.Count) total) - 48px + 20px preview"
    ))

    for ($i = 0; $i -lt $Generated.Count; $i++) {
        $Item = $Generated[$i]
        $Col = $i % $Cols
        $Row = [math]::Floor($i / $Cols)
        $X = $Pad + $Col * $CellW
        $Y = $Pad + $HeaderH + $Row * $CellH
        $X2 = $X + $CellW - 12
        $Y2 = $Y + $CellH - 10
        $PillX1 = $X + 68
        $PillY1 = $Y + 14
        $PillX2 = $X2 - 12
        $PillY2 = $Y + 44

        $AllArgs.AddRange([string[]]@(
            '-fill', '#2b2d31', '-draw', "roundrectangle $X,$Y $X2,$Y2 10,10",
            '-fill', '#383a40', '-draw', "roundrectangle $PillX1,$PillY1 $PillX2,$PillY2 15,15",
            '(', $Item.Path, '-resize', '48x48', ')', '-geometry', "+$($X + 12)+$($Y + 12)", '-composite',
            '(', $Item.Path, '-resize', '20x20', ')', '-geometry', "+$($PillX1 + 10)+$($PillY1 + 5)", '-composite',
            '-fill', '#f2f3f5', '-pointsize', '12', '-annotate', "+$($PillX1 + 36)+$($PillY1 + 8)", ":$($Item.Name):",
            '-fill', '#949ba4', '-pointsize', '11', '-annotate', "+$($PillX1 + 4)+$($Y + 52)", "$($Item.SizeKB) KB"
        ))
    }

    $AllPreviewPath = Join-Path $PreviewDir 'all_emojis.png'
    $AllArgs.Add($AllPreviewPath)
    & magick @AllArgs
    if ($LASTEXITCODE -ne 0) { Write-Error "Failed to build all-emojis preview"; exit 1 }

    Write-Host ""
    Write-Host "Generated preview sheets in $PreviewDir" -ForegroundColor Cyan
}

Write-Host ""
Write-Host "Built $($Generated.Count) Discord emoji(s) in $OutputDir" -ForegroundColor Green
