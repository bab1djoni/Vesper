[CmdletBinding()]
param(
    [string] $PublishDirectory = '',

    [string] $OutputDirectory = '',

    [string] $Version = '',

    [string] $Wix = '',

    [string] $UiExtension = '',

    [switch] $SkipZip,

    [switch] $Verify
)

$ErrorActionPreference = 'Stop'

$windowsDir = $PSScriptRoot
$repoRoot = Split-Path $windowsDir -Parent
$toolsRoot = Join-Path (Split-Path $repoRoot -Parent) 'tools'
$repoToolsRoot = Join-Path $repoRoot 'tools'
$installerDir = Join-Path $windowsDir 'installer'

function Resolve-AbsolutePath {
    param([string] $Path)

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }
    $base = (Get-Location).ProviderPath
    return [System.IO.Path]::GetFullPath((Join-Path $base $Path))
}

function Assert-PublishFile {
    param(
        [string] $Root,
        [string] $RelativePath
    )

    $path = Join-Path $Root $RelativePath
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Required file is missing from publish directory: $RelativePath ($Root)"
    }
    if ((Get-Item -LiteralPath $path).Length -le 0) {
        throw "Required file is empty in publish directory: $RelativePath ($Root)"
    }
}

function Assert-PeX64 {
    param([string] $Path, [string] $DisplayName)

    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 64 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "$DisplayName is not a PE executable: $Path"
    }
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or ($peOffset + 6) -gt $bytes.Length -or
        $bytes[$peOffset] -ne 0x50 -or $bytes[$peOffset + 1] -ne 0x45 -or
        $bytes[$peOffset + 2] -ne 0 -or $bytes[$peOffset + 3] -ne 0) {
        throw "$DisplayName has an invalid PE header: $Path"
    }
    $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    if ($machine -ne 0x8664) {
        throw ("$DisplayName is not an x64 image (machine 0x{0:X4}): {1}" -f $machine, $Path)
    }
}

function Assert-FontFile {
    param([string] $Path, [string] $DisplayName)

    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 12) {
        throw "$DisplayName is too small to be a font: $Path"
    }
    $isTrueType = $bytes[0] -eq 0 -and $bytes[1] -eq 1 -and $bytes[2] -eq 0 -and $bytes[3] -eq 0
    $tag = [System.Text.Encoding]::ASCII.GetString($bytes, 0, 4)
    if (-not $isTrueType -and $tag -ne 'OTTO' -and $tag -ne 'ttcf') {
        throw "$DisplayName does not have a TrueType/OpenType header: $Path"
    }
}

function Resolve-Wix {
    param([string] $Requested)

    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        $candidates.Add((Resolve-AbsolutePath $Requested))
    }
    else {
        $candidates.Add((Join-Path $toolsRoot 'wix\wix.exe'))
        $candidates.Add((Join-Path $repoToolsRoot 'wix\wix.exe'))
    }

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).ProviderPath
        }
    }

    if ([string]::IsNullOrWhiteSpace($Requested)) {
        $command = Get-Command 'wix.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($command -and $command.Source) {
            return $command.Source
        }
    }

    throw "WiX Toolset was not found. Install portable WiX 6.0.2 into $toolsRoot\wix or pass -Wix <path to wix.exe>."
}

function Resolve-UiExtension {
    param([string] $Requested)

    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        $path = Resolve-AbsolutePath $Requested
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "WiX UI extension was not found: $path"
        }
        return $path
    }

    foreach ($root in @((Join-Path $toolsRoot 'wix-ext'), (Join-Path $repoToolsRoot 'wix-ext'))) {
        if (Test-Path -LiteralPath $root -PathType Container) {
            $found = Get-ChildItem -LiteralPath $root -Recurse -Filter 'WixToolset.UI.wixext.dll' -File -ErrorAction SilentlyContinue |
                Sort-Object FullName |
                Select-Object -Last 1
            if ($found) {
                return $found.FullName
            }
        }
    }

    throw "WiX UI extension was not found under $toolsRoot\wix-ext. Extract WixToolset.UI.wixext 6.0.2 there or pass -UiExtension <path to WixToolset.UI.wixext.dll>."
}

function Get-PublishVersion {
    param(
        [string] $Root,
        [string] $Requested
    )

    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        if ($Requested -notmatch '^\d+\.\d+\.\d+$') {
            throw "Version must contain three numeric parts, for example 1.8.4: $Requested"
        }
        return $Requested
    }

    $exe = Join-Path $Root 'Vesper.exe'
    $fileVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion
    if ($fileVersion -notmatch '^(\d+)\.(\d+)\.(\d+)(\.\d+)?$') {
        throw "Cannot read Vesper version from Vesper.exe FileVersion '$fileVersion'. Pass -Version."
    }
    $result = "$($Matches[1]).$($Matches[2]).$($Matches[3])"
    if ($result -eq '0.0.0') {
        throw "Vesper.exe FileVersion is '$fileVersion'. Pass -Version."
    }
    return $result
}

function New-PublishZip {
    param(
        [string] $Root,
        [string] $ZipPath,
        [string] $RootFolderName
    )

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $items = New-Object System.Collections.Generic.List[object]
    foreach ($file in (Get-ChildItem -LiteralPath $Root -Recurse -File)) {
        $relative = $file.FullName.Substring($Root.Length + 1)
        $items.Add([pscustomobject]@{
            File = $file
            Relative = $relative
            EntryName = $RootFolderName + '/' + $relative.Replace('\', '/')
        })
    }
    $sorted = @($items | Sort-Object -Property Relative)
    $expectedSize = @{}
    foreach ($item in $sorted) {
        $expectedSize[$item.EntryName] = $item.File.Length
    }

    if (Test-Path -LiteralPath $ZipPath) {
        Remove-Item -LiteralPath $ZipPath -Force
    }
    $stamp = [DateTimeOffset]::Parse('2000-01-01T00:00:00Z')
    $stream = [System.IO.File]::Open($ZipPath, [System.IO.FileMode]::CreateNew)
    try {
        $archive = New-Object System.IO.Compression.ZipArchive($stream, [System.IO.Compression.ZipArchiveMode]::Create, $false, [System.Text.Encoding]::UTF8)
        try {
            foreach ($item in $sorted) {
                $entry = $archive.CreateEntry($item.EntryName, [System.IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = $stamp
                $sourceStream = [System.IO.File]::OpenRead($item.File.FullName)
                try {
                    $entryStream = $entry.Open()
                    try {
                        $sourceStream.CopyTo($entryStream)
                    }
                    finally {
                        $entryStream.Dispose()
                    }
                }
                finally {
                    $sourceStream.Dispose()
                }
            }
        }
        finally {
            $archive.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }

    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $entries = @($zip.Entries | Where-Object { -not $_.FullName.EndsWith('/') })
        if ($entries.Count -ne $sorted.Count) {
            throw "ZIP entry count mismatch: expected $($sorted.Count), got $($entries.Count)"
        }
        $actual = @{}
        foreach ($entry in $entries) {
            $actual[$entry.FullName] = $entry.Length
        }
        if ($actual.Count -ne $expectedSize.Count) {
            throw "ZIP contains duplicate or unexpected entries."
        }
        foreach ($item in $sorted) {
            if (-not $actual.ContainsKey($item.EntryName)) {
                throw "ZIP is missing $($item.EntryName)"
            }
            if ([long]$actual[$item.EntryName] -ne [long]$item.File.Length) {
                throw "ZIP size mismatch for $($item.EntryName)"
            }
        }
    }
    finally {
        $zip.Dispose()
    }
}

function Get-Sha256 {
    param([string] $Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

if ([string]::IsNullOrWhiteSpace($PublishDirectory)) {
    $PublishDirectory = Join-Path $windowsDir 'out'
}
$publishDir = Resolve-AbsolutePath $PublishDirectory
if (-not (Test-Path -LiteralPath $publishDir -PathType Container)) {
    throw "Publish directory was not found: $publishDir. Build it with windows\build.ps1 first."
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $windowsDir 'dist'
}
$outputDir = Resolve-AbsolutePath $OutputDirectory
if ($outputDir.TrimEnd('\') -ieq $publishDir.TrimEnd('\')) {
    throw "Output directory must differ from publish directory: $outputDir"
}
if ($outputDir.StartsWith($publishDir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Output directory must not be inside publish directory: $outputDir"
}

$wxsPath = Join-Path $installerDir 'Vesper.wxs'
$wxlPath = Join-Path $installerDir 'WixUI_ru-ru.wxl'
$iconPath = Join-Path $windowsDir 'Vesper.ico'

foreach ($requiredToolFile in @($wxsPath, $wxlPath, $iconPath)) {
    if (-not (Test-Path -LiteralPath $requiredToolFile -PathType Leaf)) {
        throw "Packaging input was not found: $requiredToolFile"
    }
}

Write-Host '[1/5] Проверка каталога publish...'
$requiredFiles = @(
    'Vesper.exe',
    'Vesper.dll',
    'Vesper.deps.json',
    'Vesper.runtimeconfig.json',
    'vesper-engine.exe',
    'vesper_playback.dll',
    'LibVLCSharp.dll',
    'LibVLCSharp.WPF.dll',
    'Onest.ttf',
    'Unbounded.ttf',
    'THIRD-PARTY-NOTICES.md',
    'LICENSE-ENGINE.txt',
    'LICENSE-RUST.txt',
    'LICENSE-LIBVLC.txt',
    'LICENSE-ONEST.txt',
    'LICENSE-UNBOUNDED.txt'
)
foreach ($relative in $requiredFiles) {
    Assert-PublishFile $publishDir $relative
}

foreach ($relative in @('libvlc\win-x64\libvlc.dll', 'libvlc\win-x64\libvlccore.dll')) {
    Assert-PublishFile $publishDir $relative
}
$pluginsDir = Join-Path $publishDir 'libvlc\win-x64\plugins'
if (-not (Test-Path -LiteralPath $pluginsDir -PathType Container)) {
    throw "VLC plugins directory is missing: $pluginsDir"
}
foreach ($pluginSubdir in @('codec', 'demux', 'access')) {
    if (-not (Test-Path -LiteralPath (Join-Path $pluginsDir $pluginSubdir) -PathType Container)) {
        throw "VLC plugins\$pluginSubdir directory is missing: $pluginsDir"
    }
}
$pluginCount = @(Get-ChildItem -LiteralPath $pluginsDir -Recurse -File -ErrorAction SilentlyContinue).Count
if ($pluginCount -eq 0) {
    throw "VLC plugins directory is empty: $pluginsDir"
}

Assert-FontFile (Join-Path $publishDir 'Onest.ttf') 'Onest.ttf'
Assert-FontFile (Join-Path $publishDir 'Unbounded.ttf') 'Unbounded.ttf'

$iconBytes = [System.IO.File]::ReadAllBytes($iconPath)
if ($iconBytes.Length -lt 6 -or $iconBytes[0] -ne 0 -or $iconBytes[1] -ne 0 -or $iconBytes[2] -ne 1 -or $iconBytes[3] -ne 0) {
    throw "Vesper.ico is not a valid icon file: $iconPath"
}
$iconCheck = $false
try {
    Add-Type -AssemblyName System.Drawing
    $associatedIcon = [System.Drawing.Icon]::ExtractAssociatedIcon((Join-Path $publishDir 'Vesper.exe'))
    if ($null -ne $associatedIcon) {
        $iconCheck = $true
        $associatedIcon.Dispose()
    }
}
catch {
    throw "Cannot verify the embedded icon in Vesper.exe: $($_.Exception.Message)"
}
if (-not $iconCheck) {
    throw "Vesper.exe has no embedded icon."
}

Assert-PeX64 (Join-Path $publishDir 'Vesper.exe') 'Vesper.exe'
Assert-PeX64 (Join-Path $publishDir 'vesper-engine.exe') 'vesper-engine.exe'
Assert-PeX64 (Join-Path $publishDir 'vesper_playback.dll') 'vesper_playback.dll'
Assert-PeX64 (Join-Path $publishDir 'libvlc\win-x64\libvlc.dll') 'libvlc.dll'

$fileCount = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File).Count
$engineSize = (Get-Item -LiteralPath (Join-Path $publishDir 'vesper-engine.exe')).Length / 1MB
$libVlcVersion = (Get-Item -LiteralPath (Join-Path $publishDir 'libvlc\win-x64\libvlc.dll')).VersionInfo.FileVersion
Write-Host ("  Files: {0}; engine: {1:N1} MB; VLC plugins: {2}; libvlc version: {3}" -f $fileCount, $engineSize, $pluginCount, $libVlcVersion)

$resolvedVersion = Get-PublishVersion -Root $publishDir -Requested $Version
Write-Host "  Version: $resolvedVersion"

Write-Host '[2/5] Проверка инструментов упаковки...'
$wixExe = Resolve-Wix -Requested $Wix
$uiExtensionPath = Resolve-UiExtension -Requested $UiExtension
Write-Host "  WiX: $wixExe"
Write-Host "  UI extension: $uiExtensionPath"

$outputCreated = $false
if (-not (Test-Path -LiteralPath $outputDir)) {
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
    $outputCreated = $true
}

$stagingDir = Join-Path ([System.IO.Path]::GetTempPath()) ('vesper-package-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
$msiStaging = Join-Path $stagingDir 'Vesper.msi'
$zipStaging = Join-Path $stagingDir 'Vesper.zip'
$msiName = "Vesper-$resolvedVersion-win-x64.msi"
$zipName = "Vesper-$resolvedVersion-win-x64.zip"
$msiPath = Join-Path $outputDir $msiName
$zipPath = Join-Path $outputDir $zipName
$sumsPath = Join-Path $outputDir 'SHA256SUMS.txt'

try {
    Write-Host '[3/5] Сборка MSI (WiX)...'
    $wixArgs = @(
        'build',
        '-arch', 'x64',
        '-ext', $uiExtensionPath,
        '-loc', $wxlPath,
        '-culture', 'ru-RU',
        '-pdbtype', 'none',
        '-d', "Version=$resolvedVersion",
        '-d', "PublishDir=$publishDir",
        '-d', "IconPath=$iconPath",
        '-o', $msiStaging,
        $wxsPath
    )
    & $wixExe @wixArgs
    if ($LASTEXITCODE -ne 0) {
        throw "wix build failed with exit code $LASTEXITCODE"
    }
    if (-not (Test-Path -LiteralPath $msiStaging -PathType Leaf)) {
        throw "wix build did not produce $msiStaging"
    }
    if (Test-Path -LiteralPath $msiPath) {
        Remove-Item -LiteralPath $msiPath -Force
    }
    Move-Item -LiteralPath $msiStaging -Destination $msiPath

    if (-not $SkipZip) {
        Write-Host '[4/5] Упаковка ZIP...'
        New-PublishZip -Root $publishDir -ZipPath $zipStaging -RootFolderName ("Vesper-$resolvedVersion-win-x64")
        if (Test-Path -LiteralPath $zipPath) {
            Remove-Item -LiteralPath $zipPath -Force
        }
        Move-Item -LiteralPath $zipStaging -Destination $zipPath
    }
    else {
        Write-Host '[4/5] Упаковка ZIP пропущена (-SkipZip).'
    }

    Write-Host '[5/5] Контрольные суммы и итог...'
    $sumLines = New-Object System.Collections.Generic.List[string]
    $sumLines.Add(("{0}  {1}" -f (Get-Sha256 $msiPath), $msiName))
    if (-not $SkipZip) {
        $sumLines.Add(("{0}  {1}" -f (Get-Sha256 $zipPath), $zipName))
    }
    [System.IO.File]::WriteAllLines($sumsPath, $sumLines.ToArray(), (New-Object System.Text.UTF8Encoding($false)))

    $msiInfo = Get-Item -LiteralPath $msiPath
    Write-Host ''
    Write-Host "Готово. Версия: $resolvedVersion"
    Write-Host ("  {0}  {1:N1} MB  SHA256 {2}" -f $msiName, ($msiInfo.Length / 1MB), $sumLines[0].Split(' ')[0])
    if (-not $SkipZip) {
        $zipInfo = Get-Item -LiteralPath $zipPath
        Write-Host ("  {0}  {1:N1} MB  SHA256 {2}" -f $zipName, ($zipInfo.Length / 1MB), $sumLines[1].Split(' ')[0])
    }
    Write-Host "  Output: $outputDir"
    Write-Host "  Checksums: $sumsPath"

    if ($Verify) {
        Write-Host ''
        Write-Host 'Проверка MSI через административный образ (без установки в профиль)...'
        $verifyScript = Join-Path $installerDir 'Verify-Msi.ps1'
        & $verifyScript -MsiPath $msiPath -PublishDirectory $publishDir -Version $resolvedVersion
    }
}
finally {
    if (Test-Path -LiteralPath $stagingDir) {
        Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($outputCreated -and (Test-Path -LiteralPath $outputDir)) {
        $left = @(Get-ChildItem -LiteralPath $outputDir -Force -ErrorAction SilentlyContinue)
        if ($left.Count -eq 0) {
            Remove-Item -LiteralPath $outputDir -Force -ErrorAction SilentlyContinue
        }
    }
}
