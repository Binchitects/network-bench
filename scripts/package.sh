#!/usr/bin/env bash
# Builds the release packages: one archive per platform with both programs (no .NET needed to run them).
#   scripts/package.sh                         # every platform this system can build
#   scripts/package.sh linux-x64 win-x64       # just these
# Output: artifacts/netbench-<version>-<platform>.tar.gz (Windows: .zip)
# macOS packages are built on macOS only: Apple silicon refuses unsigned programs and the SDK signs them there.
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet=${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}
version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' src/Directory.Build.props)
rids=("$@")
if [ ${#rids[@]} -eq 0 ]; then
    if [ "$(uname)" = Darwin ]; then rids=(osx-arm64 osx-x64)
    else rids=(linux-x64 linux-arm64 linux-musl-x64 linux-musl-arm64 win-x64 win-arm64); fi
fi
mkdir -p artifacts
for rid in "${rids[@]}"; do
    name=netbench-$version-$rid
    stage=artifacts/stage/$name
    rm -rf "$stage"; mkdir -p "$stage"
    for project in MemBench MemServe; do
        "$dotnet" publish "src/$project/$project.csproj" -c Release -r "$rid" --self-contained --nologo -v quiet \
            -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "$stage"
    done
    cp LICENSE README.md CHANGELOG.md "$stage/"
    case $rid in
        win-*) (cd artifacts/stage && rm -f "../$name.zip" && zip -qr "../$name.zip" "$name"); out=artifacts/$name.zip ;;
        *) tar -C artifacts/stage -czf "artifacts/$name.tar.gz" "$name"; out=artifacts/$name.tar.gz ;;
    esac
    echo "$out ($(du -h "$out" | cut -f1))"
done
rm -rf artifacts/stage
