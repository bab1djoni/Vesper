[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string] $Configuration = 'Release',

    [string] $OutputDirectory = '',

    [string] $DotNet = '',

    [string] $Go = '',

    [switch] $SkipEngine
)

$ErrorActionPreference = 'Stop'

$windowsDir = $PSScriptRoot
$repoRoot = Split-Path $windowsDir -Parent
$projectFile = Join-Path $windowsDir 'Vesper.csproj'
$engineDir = Join-Path $repoRoot 'engine'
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

$goCandidates = @()
if (-not [string]::IsNullOrWhiteSpace($env:GOROOT)) {
    $goCandidates += (Join-Path $env:GOROOT 'bin\go.exe')
}
$goCandidates += @(
    (Join-Path (Split-Path $repoRoot -Parent) 'tools\go\bin\go.exe'),
    (Join-Path $repoRoot 'tools\go\bin\go.exe'),
    'C:\Program Files\Go\bin\go.exe',
    (Join-Path $env:LOCALAPPDATA 'Programs\Go\bin\go.exe'),
    'go'
)
if (-not $SkipEngine) {
    $goExe = Resolve-Tool -Requested $Go -Fallbacks $goCandidates -DisplayName 'Go'
}

if (-not (Test-Path -LiteralPath $projectFile -PathType Leaf)) {
    throw "Не найден проект: $projectFile"
}
if (-not $SkipEngine) {
    if (-not (Test-Path -LiteralPath (Join-Path $engineDir 'go.mod') -PathType Leaf)) {
        throw "Не найден Go-движок: $engineDir"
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
foreach ($name in @('CGO_ENABLED', 'CGO_LDFLAGS', 'GOOS', 'GOARCH', 'GOTOOLCHAIN', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_NOLOGO', 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE')) {
    $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
}

try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

    Write-Host '[1/3] Публикация Vesper (self-contained, win-x64)…'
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
    & $dotnetExe @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish завершился с кодом $LASTEXITCODE"
    }

    $vesperExe = Join-Path $outputDir 'Vesper.exe'
    if (-not (Test-Path -LiteralPath $vesperExe -PathType Leaf)) {
        throw "После публикации не найден Vesper.exe в $outputDir"
    }

    if (-not $SkipEngine) {
        Write-Host '[2/3] Сборка torrent-движка (Rust и Go, windows/amd64)…'
        $env:CGO_ENABLED = '1'
        $env:CGO_LDFLAGS = & (Join-Path $engineDir 'build-rust.ps1')
        $env:GOOS = 'windows'
        $env:GOARCH = 'amd64'
        $env:GOTOOLCHAIN = 'local'

        $engineExe = Join-Path $outputDir 'vesper-engine.exe'
        Push-Location -LiteralPath $engineDir
        try {
            & $goExe build -trimpath -buildvcs=false -tags 'disable_libutp,nosqlite,noboltdb' -ldflags '-s -w -buildid=' -o $engineExe .
            if ($LASTEXITCODE -ne 0) {
                throw "go build завершился с кодом $LASTEXITCODE"
            }
        }
        finally {
            Pop-Location
        }

        if (-not (Test-Path -LiteralPath $engineExe -PathType Leaf)) {
            throw "После сборки не найден vesper-engine.exe в $outputDir"
        }
    }
    else {
        Write-Host '[2/3] Сборка движка пропущена (-SkipEngine).'
    }

    Write-Host '[3/3] Проверка результата…'
    $required = @('Vesper.exe', 'LibVLCSharp.dll', 'LibVLCSharp.WPF.dll', 'Onest.ttf', 'Unbounded.ttf', 'THIRD-PARTY-NOTICES.md')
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
