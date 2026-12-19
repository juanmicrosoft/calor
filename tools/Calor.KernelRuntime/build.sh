#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
entry=c42bbabf174c2dc0b81693da4cb17ed3fdf31740
mkdir "$1"
stage=$(cd "$1" && pwd)
mkdir "$stage/entry"
git archive "$entry" Directory.Build.props Directory.Build.targets Directory.Packages.props global.json \
    src/Calor.Compiler src/Calor.Runtime scripts/verify-z3-assets.py .github/z3-binaries-4.15.7.sha256 \
    bench/phase0-agent-native/metadata-references-manifest{,-11}.json | tar -x -C "$stage/entry"
(
    cd "$stage/entry"
    bash src/Calor.Compiler/scripts/download-z3.sh
    dotnet publish src/Calor.Compiler -c Release --disable-build-servers -p:RestoreLockedMode=true -o "$stage/compiler"
)
mkdir "$stage/observer"
cp tools/Calor.KernelRuntime/Program.cs "$stage/observer/"
cp tools/Calor.KernelRuntime/Observer.csproj.in "$stage/observer/Observer.csproj"
cp "$stage/entry/global.json" "$stage/"
cd "$stage"
dotnet build observer -c Release --disable-build-servers -o bin
