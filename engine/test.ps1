param([string] $Go = 'go')
$ErrorActionPreference = 'Stop'
$previous = @{}
foreach ($name in 'CGO_ENABLED','CGO_LDFLAGS') {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name)
}
Push-Location $PSScriptRoot
try {
    & cargo test --manifest-path torrent/Cargo.toml --locked
    if ($LASTEXITCODE) { throw 'Rust tests failed' }
    $env:CGO_ENABLED = '1'
    $env:CGO_LDFLAGS = & "$PSScriptRoot/build-rust.ps1" -Loopback
    $tags = 'loopback,disable_libutp,nosqlite,noboltdb'
    & $Go test -count=1 -tags $tags ./...
    if ($LASTEXITCODE) { throw 'Engine tests failed' }
    & $Go vet -tags $tags ./...
    if ($LASTEXITCODE) { throw 'Go vet failed' }
} finally {
    Pop-Location
    foreach ($item in $previous.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($item.Key, $item.Value)
    }
}
