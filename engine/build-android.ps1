param(
    [string] $Ndk = $env:ANDROID_NDK_HOME,
    [string[]] $Abis = @('armeabi-v7a', 'x86', 'arm64-v8a', 'x86_64')
)
$ErrorActionPreference = 'Stop'
if (-not $Ndk) { throw 'Set ANDROID_NDK_HOME or pass -Ndk' }
& python (Join-Path $PSScriptRoot 'build-android.py') --ndk $Ndk --abis @Abis
if ($LASTEXITCODE) { throw 'Android engine build failed' }
