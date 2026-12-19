[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string] $Configuration = 'Release',

    [string] $OutputDirectory = '',

    [string] $DotNet = '',

    [ValidateSet('x86_64-pc-windows-gnu', 'x86_64-pc-windows-gnullvm')]
    [string] $EngineTarget = 'x86_64-pc-windows-gnu',

    [switch] $SkipEngine
)

$ErrorActionPreference = 'Stop'

$windowsDir = $PSScriptRoot
$repoRoot = Split-Path $windowsDir -Parent
$projectFile = Join-Path $windowsDir 'Vesper.csproj'
$engineDir = Join-Path $repoRoot 'engine\torrent'
$defaultOutput = Join-Path $windowsDir 'out'

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = $defaultOutput
}
$outputDir = [System.IO.Path]::GetFullPath($OutputDirectory)

function Resolve-Tool {
    param(
        [string] $Requested,
        [string[]] $Fallbacks,
        [string] $DisplayName
    )

    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        $candidates.Add($Requested)
    }
    foreach ($fallback in $Fallbacks) {
        if (-not [string]::IsNullOrWhiteSpace($fallback) -and -not $candidates.Contains($fallback)) {
            $candidates.Add($fallback)
        }
    }

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
        $command = Get-Command $candidate -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($command -and $command.Source) {
            return $command.Source
        }
    }

    throw "$DisplayName не найден. Укажите путь параметром или установите инструмент и повторите сборку. Проверенные пути: $($candidates -join '; ')"
}

$dotnetCandidates = @(
    (Join-Path (Split-Path $repoRoot -Parent) 'tools\dotnet-win8\dotnet.exe'),
    (Join-Path $repoRoot 'tools\dotnet-win8\dotnet.exe'),
    (Join-Path $windowsDir '..\tools\dotnet-win8\dotnet.exe'),
    'dotnet'
)
$dotnetExe = Resolve-Tool -Requested $DotNet -Fallbacks $dotnetCandidates -DisplayName '.NET SDK'

if (-not (Test-Path -LiteralPath $projectFile -PathType Leaf)) {
    throw "Не найден проект: $projectFile"
}
if (-not $SkipEngine) {
    $manifest = Join-Path $engineDir 'Cargo.toml'
    if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) {
        throw "Не найден манифест движка $manifest"
    }
    $cargoExe = (Get-Command cargo -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $targetDir = if ($env:CARGO_TARGET_DIR) {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($env:CARGO_TARGET_DIR)
    } else {
        Join-Path $engineDir 'target'
    }
}

# Чистим только штатную папку out, чтобы сборка была воспроизводимой.
if ($outputDir -eq [System.IO.Path]::GetFullPath($defaultOutput) -and (Test-Path -LiteralPath $outputDir)) {
    Remove-Item -LiteralPath $outputDir -Recurse -Force
}
if (-not (Test-Path -LiteralPath $outputDir)) {
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
}

$savedEnvironment = @{}
foreach ($name in @('DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_NOLOGO', 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE')) {
    $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
}

try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

    if (-not $SkipEngine) {
        Write-Host "[1/3] Сборка движка и библиотеки воспроизведения на Rust ($EngineTarget)…"
        # Panic locations must not include the local profile or build directory.
        $cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $HOME '.cargo' }
        $savedEnvironment['CARGO_ENCODED_RUSTFLAGS'] = $env:CARGO_ENCODED_RUSTFLAGS
        $env:CARGO_ENCODED_RUSTFLAGS = @(
            "--remap-path-prefix=$repoRoot=/vesper",
            "--remap-path-prefix=$targetDir=/target",
            "--remap-path-prefix=$cargoHome=/cargo"
        ) -join [char]31
        $rustArgs = @('--locked', '--release', '--manifest-path', $manifest,
                        '--target', $EngineTarget, '--target-dir', $targetDir)
        if ($EngineTarget -eq 'x86_64-pc-windows-gnullvm') {
            # Prefer the static runtime over libunwind.dll.a in LLVM-MinGW's library path.
            $unwind = & x86_64-w64-mingw32-clang -print-file-name=libunwind.a
            if ($LASTEXITCODE -or -not (Test-Path -LiteralPath $unwind -PathType Leaf)) {
                throw 'LLVM-MinGW: libunwind.a не найдена'
            }
            $runtime = Join-Path $targetDir "$EngineTarget\static-runtime"
            New-Item -ItemType Directory -Force -Path $runtime | Out-Null
            Copy-Item -LiteralPath $unwind -Destination $runtime -Force
            $rustArgs += @('--', '-L', "native=$runtime")
        }
        & $cargoExe rustc --lib -p vesper-playback @rustArgs
        if ($LASTEXITCODE -ne 0) {
            throw "Не удалось собрать vesper_playback.dll, код $LASTEXITCODE"
        }
        $playbackDll = Join-Path $targetDir "$EngineTarget\release\vesper_playback.dll"
        & $cargoExe rustc --bin vesper-engine -p vesper-torrent @rustArgs
        if ($LASTEXITCODE -ne 0) {
            throw "cargo rustc завершился с кодом $LASTEXITCODE"
        }
        $engineExe = Join-Path $targetDir "$EngineTarget\release\vesper-engine.exe"
        Copy-Item -LiteralPath $engineExe -Destination $outputDir -Force
    }
    else {
        Write-Host '[1/3] Сборка движка пропущена (-SkipEngine).'
    }

    Write-Host '[2/3] Публикация Vesper (self-contained, win-x64)…'
    $publishArgs = @(
        'publish', $projectFile,
        '-c', $Configuration,
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-o', $outputDir,
        '-nologo',
        '-p:Platform=x64',
        '-p:PublishSingleFile=false',
        '-p:DebugType=None',
        '-p:DebugSymbols=false',
        '-p:Deterministic=true',
        '-p:ContinuousIntegrationBuild=true'
    )
    if (-not $SkipEngine) {
        $publishArgs += "-p:VESPER_PLAYBACK_LIB=$playbackDll"
    }
    & $dotnetExe @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish завершился с кодом $LASTEXITCODE"
    }

    $vesperExe = Join-Path $outputDir 'Vesper.exe'
    if (-not (Test-Path -LiteralPath $vesperExe -PathType Leaf)) {
        throw "После публикации не найден Vesper.exe в $outputDir"
    }

    Write-Host '[3/3] Проверка результата…'
    $required = @('Vesper.exe', 'vesper_playback.dll', 'LibVLCSharp.dll', 'LibVLCSharp.WPF.dll', 'Onest.ttf', 'Unbounded.ttf', 'THIRD-PARTY-NOTICES.md')
    if (-not $SkipEngine) {
        $required += 'vesper-engine.exe'
    }
    foreach ($name in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $outputDir $name) -PathType Leaf)) {
            throw "В выводе отсутствует обязательный файл: $name"
        }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $outputDir 'libvlc'))) {
        Write-Warning 'Папка libvlc не найдена в выводе. Проверьте пакет VideoLAN.LibVLC.Windows.'
    }

    Write-Host ''
    Write-Host "Готово. Конфигурация: $Configuration, платформа: win-x64"
    Write-Host "Папка выпуска: $outputDir"
    Get-ChildItem -LiteralPath $outputDir -Filter 'Vesper.exe' | ForEach-Object { Write-Host ("  {0}  {1:N1} МБ" -f $_.Name, ($_.Length / 1MB)) }
    if (-not $SkipEngine) {
        Get-ChildItem -LiteralPath $outputDir -Filter 'vesper-engine.exe' | ForEach-Object { Write-Host ("  {0}  {1:N1} МБ" -f $_.Name, ($_.Length / 1MB)) }
    }
}
finally {
    foreach ($item in $savedEnvironment.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($item.Key, $item.Value)
    }
}
