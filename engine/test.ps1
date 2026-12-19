$ErrorActionPreference = 'Stop'
$manifest = Join-Path $PSScriptRoot 'torrent/Cargo.toml'
& cargo test --locked --manifest-path $manifest --features loopback-test
if ($LASTEXITCODE) { throw 'Engine tests failed' }
if ($env:VESPER_TEST_TORRENT) {
    & cargo test --locked --manifest-path $manifest --lib public_torrent -- --ignored
    if ($LASTEXITCODE) { throw 'Public torrent test failed' }
}
