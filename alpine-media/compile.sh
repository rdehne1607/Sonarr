#!/bin/sh
set -eu
case "$APP" in
Ombi) project=Ombi/src/Ombi/Ombi.csproj;;
jellyfin) project=jellyfin/Jellyfin.Server/Jellyfin.Server.csproj;;
*) project=$APP/src/NzbDrone.Console/$APP.Console.csproj;;
esac
export DOTNET_PROCESSOR_COUNT=2
echo '<configuration><packageSources><clear/><add key="offline" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>' >/tmp/offline.config
strict=false
if [ "$APP" = Readarr ];then strict=true;fi
set -- -p:RestoreConfigFile=/tmp/offline.config -m:1 -p:BuildInParallel=false "-p:SolutionDir=$PWD/$APP/src/" -p:NCrunch=1 -p:SentryUploadSymbols=false -p:RunAnalyzers=false -p:TreatWarningsAsErrors="$strict" -p:NuGetAudit=false -p:SelfContained=false -p:RuntimeIdentifier= -p:UseAppHost=false -p:RuntimeIdentifiers= -v:q
dotnet --info | grep -E 'RID:|OS Version'
config=Release
if [ "$APP" = Ombi ]; then config=Release; fi
dotnet build "$project" -c "$config" "$@" --source https://api.nuget.org/v3/index.json
case "$APP" in
 *arr) dotnet build "$APP/src/NzbDrone.Mono/$APP.Mono.csproj" "$@" --source https://api.nuget.org/v3/index.json;;
esac
if [ "$APP" = Readarr ]; then
    # Readarr loads Mono.Posix dynamically outside the console dependency graph.
    # Stage its bundled musl helper beside the loaded .NET assembly.
    native=Readarr/_output/net10.0/runtimes/linux-musl-x64
    cp "$native/native/libMonoPosixHelper.so" "$native/lib/netstandard2.0/"
fi
