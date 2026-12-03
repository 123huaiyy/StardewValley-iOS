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

$shellIpa = (Get-ChildItem -LiteralPath $CiArtifactDir -Recurse -Filter "StardewValley-iOS-Shell-unsigned.ipa" -File | Select-Object -First 1).FullName
$dotnetZip = (Get-ChildItem -LiteralPath $CiArtifactDir -Recurse -Filter "SVMono-dotnet-base.zip" -File | Select-Object -First 1).FullName
$patcherExe = (Get-ChildItem -LiteralPath $CiArtifactDir -Recurse -Filter "SVMono.SmapiPatcher.exe" -File | Select-Object -First 1).FullName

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

    # Remove stale root _CodeSignature from the shell IPA since Info.plist/dotnet/Content/AppIcon were added locally.
    $rootSig = Join-Path $appDir "_CodeSignature"
    if (Test-Path -LiteralPath $rootSig) {
        Remove-Item -LiteralPath $rootSig -Recurse -Force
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

    # Patch ZIP Central Directory VersionMadeBy HostOS byte from 0 (DOS) -> 3 (Unix) so iOS unzippers
    # (LiveContainer / TrollStore / SideStore / libzip) honor 0100755 executable bits on Mach-O binaries!
    $patchFs = [System.IO.File]::Open($finalIpa, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite)
    try {
        $tailLen = [Math]::Min($patchFs.Length, 65536)
        $tail = New-Object byte[] $tailLen
        $patchFs.Seek($patchFs.Length - $tailLen, [System.IO.SeekOrigin]::Begin) | Out-Null
        $patchFs.Read($tail, 0, $tailLen) | Out-Null
        $eocd = -1
        for ($i = $tailLen - 22; $i -ge 0; $i--) {
            if ($tail[$i] -eq 0x50 -and $tail[$i+1] -eq 0x4B -and $tail[$i+2] -eq 0x05 -and $tail[$i+3] -eq 0x06) {
                $eocd = $i; break
            }
        }
        if ($eocd -lt 0) { throw "ZIP EOCD header not found" }
        $cdSize = [BitConverter]::ToUInt32($tail, $eocd + 12)
        $cdOffset = [BitConverter]::ToUInt32($tail, $eocd + 16)
        $cdBuf = New-Object byte[] $cdSize
        $patchFs.Seek($cdOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
        $patchFs.Read($cdBuf, 0, $cdSize) | Out-Null

        $pos = 0
        $patchedCd = 0
        while ($pos + 46 -le $cdBuf.Length) {
            if ($cdBuf[$pos] -ne 0x50 -or $cdBuf[$pos+1] -ne 0x4B -or $cdBuf[$pos+2] -ne 0x01 -or $cdBuf[$pos+3] -ne 0x02) {
                throw "Invalid Central Directory signature at offset $pos"
            }
            # VersionMadeBy is at offset +4 (low byte = ZIP spec version, high byte = HostOS = 3 for Unix)
            $cdBuf[$pos + 5] = 0x03
            $nameLen = [BitConverter]::ToUInt16($cdBuf, $pos + 28)
            $extraLen = [BitConverter]::ToUInt16($cdBuf, $pos + 30)
            $commentLen = [BitConverter]::ToUInt16($cdBuf, $pos + 32)
            $pos += 46 + $nameLen + $extraLen + $commentLen
            $patchedCd++
        }
        $patchFs.Seek($cdOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
        $patchFs.Write($cdBuf, 0, $cdBuf.Length)
        Write-Host "  Set Unix HostOS (0x03) on $patchedCd ZIP Central Directory entries"
    }
    finally {
        $patchFs.Dispose()
    }

    # Verify zip integrity, required assemblies, Unix exec bits, and SHA-256
    $verify = [System.IO.Compression.ZipFile]::OpenRead($finalIpa)
    try {
        $entryCount = $verify.Entries.Count
        foreach ($must in @(
            "Payload/StardewValley.app/StardewValley",
            "Payload/StardewValley.app/Info.plist",
            "Payload/StardewValley.app/Frameworks/libSkiaSharp.framework/libSkiaSharp",
            "Payload/StardewValley.app/dotnet/System.Private.CoreLib.dll",
            "Payload/StardewValley.app/dotnet/StardewModdingAPI.dll",
            "Payload/StardewValley.app/dotnet/Stardew Valley.dll",
            "Payload/StardewValley.app/dotnet/MonoGame.Framework.dll",
            "Payload/StardewValley.app/dotnet/System.Data.HashFunction.xxHash.dll",
            "Payload/StardewValley.app/dotnet/Mono.Cecil.Rocks.dll",
            "Payload/StardewValley.app/dotnet/SkiaSharp.dll",
            "Payload/StardewValley.app/dotnet/0Harmony.dll",
            "Payload/StardewValley.app/dotnet/StS2Mono.Harmony.dll",
            "Payload/StardewValley.app/dotnet/SVMono.Bootstrap.dll",
            "Payload/StardewValley.app/dotnet/SVMono.GameFixes.dll",
            "Payload/StardewValley.app/Content/Effects/ShadowRemove.mgfxo"
        )) {
            $e = $verify.GetEntry($must)
            if ($null -eq $e) { throw "Verification failed: missing $must in final IPA!" }
            if ($must -eq "Payload/StardewValley.app/StardewValley" -or $must -match '/libSkiaSharp$') {
                if (($e.ExternalAttributes -band 0xFFFF0000) -ne 0x81ED0000) {
                    throw "Verification failed: $must lacks 0100755 exec bit!"
                }
            }
        }
    }
    finally {
        $verify.Dispose()
    }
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
