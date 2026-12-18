param(
    [string] $Target = 'x86_64-pc-windows-gnu',
    [switch] $Loopback
)
$ErrorActionPreference = 'Stop'
$manifest = Join-Path $PSScriptRoot 'torrent/Cargo.toml'
$root = if ($env:CARGO_TARGET_DIR) { [IO.Path]::GetFullPath($env:CARGO_TARGET_DIR) } else { Join-Path $PSScriptRoot 'torrent/target' }
$extra = @()
if ($Loopback) {
    $root = Join-Path $root 'tests'
    $extra = @('--features', 'loopback-test')
}
& cargo build --locked --release --manifest-path $manifest --target-dir $root --target $Target @extra
if ($LASTEXITCODE) { throw "Rust build failed for $Target" }
$lib = Get-Item -LiteralPath (Join-Path $root "$Target/release/libvesper_torrent.a")
'"-L' + $lib.DirectoryName.Replace('\','/') + '"'
