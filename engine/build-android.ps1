param(
 [string] $Ndk = $env:ANDROID_NDK_HOME,
 [string[]] $Abis = @('armeabi-v7a','x86','arm64-v8a','x86_64')
)
$ErrorActionPreference='Stop'
$targets=@{
 'armeabi-v7a'=@('arm','armv7a-linux-androideabi')
 'arm64-v8a'=@('arm64','aarch64-linux-android')
 'x86'=@('386','i686-linux-android')
 'x86_64'=@('amd64','x86_64-linux-android')
}
$cc=(Resolve-Path "$Ndk/toolchains/llvm/prebuilt/windows-x86_64/bin/clang.exe").Path
$libs=Join-Path $PSScriptRoot '../app/src/main/jniLibs'
$old=@{}
foreach($name in 'CGO_ENABLED','GOOS','GOARCH','GOARM','CC','CGO_LDFLAGS'){ $old[$name]=[Environment]::GetEnvironmentVariable($name) }
Push-Location $PSScriptRoot
try{
 $env:CGO_ENABLED='1'
 $env:GOOS='android'
 $env:GOARM='7'
 foreach($abi in $Abis){
  if(!$targets.ContainsKey($abi)){throw 'Invalid ABI'}
  $env:GOARCH=$targets[$abi][0]
  $env:CC='"'+$cc+'" --target='+$targets[$abi][1]+'23'
  $rustTarget=$targets[$abi][1].Replace('armv7a-', 'armv7-')
  $rustLib=& "$PSScriptRoot/build-rust.ps1" -Target $rustTarget
  $env:CGO_LDFLAGS="$rustLib -Wl,-z,max-page-size=16384"
  $target=New-Item -ItemType Directory -Force -Path "$libs/$abi"
  go build -p 5 -trimpath -buildvcs=false -tags disable_libutp,nosqlite,noboltdb -ldflags '-s -w -buildid=' -o "$target/libvesper.so" .
  if($LASTEXITCODE){throw "Go build failed for $abi"}
  Get-Item "$target/libvesper.so" | Select-Object Name,Length,DirectoryName
 }
}finally{
 Pop-Location
 foreach($item in $old.GetEnumerator()){[Environment]::SetEnvironmentVariable($item.Key,$item.Value)}
}
