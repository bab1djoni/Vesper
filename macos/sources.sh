#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
w="${VESPER_BUILD:-$PWD/.work}"
export TMPDIR="$w" DOTNET_ROOT="$w/sdk" DOTNET_CLI_HOME="$w" HOME="$w" NUGET_PACKAGES="$w/nuget" DOTNET_PROCESSOR_COUNT=3
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
mkdir -p "$w/sdk"
if [[ ! -x "$DOTNET_ROOT/dotnet" ]];then
 curl -fsSL --retry 2 https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.428/dotnet-sdk-8.0.428-osx-arm64.tar.gz -o "$w/sdk.tgz"
 echo "c2930ce6363417165142e5610992df1430b1cf93f4b5ac31027da611a6bc089a73e7062eed0200be3e4a32db893a92c86fc27816a53521e5b041aafba0aa1215  $w/sdk.tgz" | LC_ALL=en_US.UTF-8 shasum -a 512 -c -
 tar xzf "$w/sdk.tgz" -C "$DOTNET_ROOT"
fi
bash stage.sh providers
"$DOTNET_ROOT/dotnet" "${1:-publish}" "$w/Providers/Vesper.csproj" -p:Configuration=Release -r osx-arm64 --artifacts-path "$w/net" -p:NuGetAudit=false -p:UseSharedCompilation=false
if [[ "${1:-publish}" == publish ]];then
 cp "$w/net/publish/Vesper/release_osx-arm64/vesper-sources" "$w/vesper-sources"
fi
