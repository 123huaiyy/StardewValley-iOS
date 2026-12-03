<#
.SYNOPSIS
    Packages the CI-built StardewValley-iOS-Shell-unsigned.ipa + SVMono-dotnet-base.zip
    with your local PC Stardew Valley v1.6.15 files and Android APK icon into a complete,
    single-file ready-to-install iOS IPA (LiveContainer / TrollStore / SideStore).
#>
param(
    [string]$CiArtifactDir = "E:\移植2\StardewValley-iOS\out\ci",
    [string]$PcGameDir = "E:\移植2\移植2-游戏合集整理\星露谷物语\Stardew Valley.v1.6.15",
    [string]$AndroidApk = "E:\移植2\移植2-游戏合集整理\星露谷物语\stardew-valley_v1.6.15.apk",
    [string]$OutputDir = "E:\移植2\StardewValley-iOS\dist"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Drawing

$shellIpa = Join-Path $CiArtifactDir "StardewValley-iOS-Shell-unsigned.ipa"
$dotnetZip = Join-Path $CiArtifactDir "SVMono-dotnet-base.zip"
$patcherExe = Join-Path $CiArtifactDir "SVMono.SmapiPatcher.exe"

foreach ($req in @($shellIpa, $dotnetZip, $patcherExe, (Join-Path $PcGameDir "Stardew Valley.dll"), (Join-Path $PcGameDir "Content"))) {
    if (!(Test-Path -LiteralPath $req)) {
        throw "Missing required input: $req"
    }
}

$stage = Join-Path $env:TEMP ("svmono-pack-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path $stage, $OutputDir | Out-Null

try {
    Write-Host "[1/6] Extracting iOS Shell IPA..."
    [System.IO.Compression.ZipFile]::ExtractToDirectory($shellIpa, $stage)
    $appDir = Join-Path $stage "Payload\StardewValley.app"
    if (!(Test-Path -LiteralPath $appDir)) { throw "Payload/StardewValley.app not found in shell IPA" }

    Write-Host "[2/6] Extracting SVMono-dotnet-base.zip into App bundle..."
    [System.IO.Compression.ZipFile]::ExtractToDirectory($dotnetZip, $appDir)
    $dotnetDir = Join-Path $appDir "dotnet"
    $fixesDll = Join-Path $dotnetDir "SVMono.GameFixes.dll"

    Write-Host "[3/6] Patching local PC Stardew Valley 1.6.15 assemblies for iOS (RenderApi.ES + NullSDK + AppData)..."
    & $patcherExe patch-game $PcGameDir $fixesDll $dotnetDir
    if ($LASTEXITCODE -ne 0) { throw "SVMono.SmapiPatcher patch-game failed with exit code $LASTEXITCODE" }

    # Stamp bundle version with timestamp so reinstalls always refresh Documents/dotnet cleanly
    $stampFile = Join-Path $dotnetDir "BUNDLE_STAMP.txt"
    $baseStamp = if (Test-Path $stampFile) { (Get-Content -Raw $stampFile).Trim() } else { "1.6.15" }
    $fullStamp = "$baseStamp-pc1615-$(Get-Date -Format 'yyyyMMddHHmmss')"
    [System.IO.File]::WriteAllText($stampFile, $fullStamp, (New-Object System.Text.UTF8Encoding $false))

    Write-Host "[4/6] Copying PC Content/ assets (including GLES ShadowRemove)..."
    $dstContent = Join-Path $appDir "Content"
    $srcContent = Join-Path $PcGameDir "Content"
    # Fast copy via robocopy
    $rc = (Start-Process -FilePath robocopy -ArgumentList "`"$srcContent`" `"$dstContent`" /E /NFL /NDL /NJH /NJS /NC /NS /NP /MT:16" -Wait -PassThru).ExitCode
    if ($rc -ge 8) { throw "robocopy Content failed with code $rc" }

    Write-Host "[5/6] Extracting official Stardew Valley icon from Android APK (if present)..."
    if (Test-Path -LiteralPath $AndroidApk) {
        $apkZip = [System.IO.Compression.ZipFile]::OpenRead($AndroidApk)
        try {
            $iconEntry = $apkZip.Entries |
                Where-Object { $_.FullName -match 'mipmap-xxxhdpi.*ic_launcher.*\.png$|drawable-xxxhdpi.*icon.*\.png$|ic_launcher.*\.png$' } |
                Sort-Object Length -Descending | Select-Object -First 1
            if ($iconEntry) {
                $ms = New-Object System.IO.MemoryStream
                $s = $iconEntry.Open()
                $s.CopyTo($ms); $s.Dispose()
                $ms.Position = 0
                $img = [System.Drawing.Image]::FromStream($ms)
                foreach ($spec in @(
                    @{ Name = "AppIcon60x60@2x.png"; Size = 120 },
                    @{ Name = "AppIcon60x60@3x.png"; Size = 180 },
                    @{ Name = "AppIcon76x76@2x~ipad.png"; Size = 152 },
                    @{ Name = "AppIcon83.5x83.5@2x~ipad.png"; Size = 167 }
                )) {
                    $bmp = New-Object System.Drawing.Bitmap($spec.Size, $spec.Size)
                    $g = [System.Drawing.Graphics]::FromImage($bmp)
                    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $g.Clear([System.Drawing.Color]::FromArgb(255, 42, 82, 138))
                    $g.DrawImage($img, 0, 0, $spec.Size, $spec.Size)
                    $g.Dispose()
                    $bmp.Save((Join-Path $appDir $spec.Name), [System.Drawing.Imaging.ImageFormat]::Png)
                    $bmp.Dispose()
                }
                $img.Dispose(); $ms.Dispose()

                # Inject CFBundleIcons into Info.plist if missing
                $plistPath = Join-Path $appDir "Info.plist"
                $plist = [System.IO.File]::ReadAllText($plistPath, [System.Text.Encoding]::UTF8)
                if (!$plist.Contains("CFBundleIcons")) {
                    $iconXml = @"
    <key>CFBundleIcons</key>
    <dict>
        <key>CFBundlePrimaryIcon</key>
        <dict>
            <key>CFBundleIconFiles</key>
            <array>
                <string>AppIcon60x60</string>
            </array>
        </dict>
    </dict>
    <key>CFBundleIcons~ipad</key>
    <dict>
        <key>CFBundlePrimaryIcon</key>
        <dict>
            <key>CFBundleIconFiles</key>
            <array>
                <string>AppIcon60x60</string>
                <string>AppIcon76x76</string>
                <string>AppIcon83.5x83.5</string>
            </array>
        </dict>
    </dict>
</dict>
"@
                    $plist = $plist -replace "</dict>\s*</plist>", "$iconXml`n</plist>"
                    [System.IO.File]::WriteAllText($plistPath, $plist, (New-Object System.Text.UTF8Encoding $false))
                }
                Write-Host "  Injected official Stardew Valley icons from $($iconEntry.FullName)"
            }
        }
        finally {
            $apkZip.Dispose()
        }
    }

    Write-Host "[6/6] Compressing final StardewValley-1.6.15-iOS-SMAPI-unsigned.ipa..."
    $finalIpa = Join-Path $OutputDir "StardewValley-1.6.15-iOS-SMAPI-unsigned.ipa"
    if (Test-Path -LiteralPath $finalIpa) { Remove-Item -LiteralPath $finalIpa -Force }

    # Use ZipArchive with Unix forward-slash paths and preserve executable bit on StardewValley Mach-O!
    $fs = [System.IO.File]::Create($finalIpa)
    $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $payloadRoot = Join-Path $stage "Payload"
        $files = Get-ChildItem -LiteralPath $payloadRoot -Recurse -File
        foreach ($f in $files) {
            $rel = "Payload/" + $f.FullName.Substring($payloadRoot.Length + 1).Replace('\', '/')
            $level = if ($rel -match '\.(xnb|png|wav|ogg|xwb|xsb)$') {
                [System.IO.Compression.CompressionLevel]::Fastest
            } else {
                [System.IO.Compression.CompressionLevel]::Optimal
            }
            $entry = $zip.CreateEntry($rel, $level)
            # Mark Mach-O binaries executable in Unix external attributes (0100755 << 16)
            if ($rel -eq "Payload/StardewValley.app/StardewValley" -or $rel -match '/libSkiaSharp$') {
                $entry.ExternalAttributes = (0x81ED -shl 16)
            } else {
                $entry.ExternalAttributes = (0x81A4 -shl 16)
            }
            $es = $entry.Open()
            $srcStream = [System.IO.File]::OpenRead($f.FullName)
            $srcStream.CopyTo($es)
            $srcStream.Dispose()
            $es.Dispose()
        }
    }
    finally {
        $zip.Dispose()
        $fs.Dispose()
    }

    # Verify zip integrity & SHA-256
    $verify = [System.IO.Compression.ZipFile]::OpenRead($finalIpa)
    $entryCount = $verify.Entries.Count
    $verify.Dispose()
    $hash = (Get-FileHash -LiteralPath $finalIpa -Algorithm SHA256).Hash.ToLowerInvariant()
    $sizeMB = [Math]::Round((Get-Item -LiteralPath $finalIpa).Length / 1MB, 2)

    Write-Host ""
    Write-Host "================================================================="
    Write-Host "SUCCESS: $finalIpa"
    Write-Host "Size   : $sizeMB MB ($entryCount entries)"
    Write-Host "SHA256 : $hash"
    Write-Host "================================================================="
}
finally {
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
