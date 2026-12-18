#!/usr/bin/env bash
# Run from the Calor checkout with the matching Release CLI on PATH.
set -euo pipefail
work=${1:?Supply a fresh absolute directory outside the checkout}
fixture=$PWD/tests/FirstRun
mkdir "$work/repo" "$work/migration" "$work/evidence"
dotnet pack src/Calor.Sdk -c Release -o "$work/feed"
version=$(calor --version)
export NUGET_PACKAGES="$work/packages"
# The runner supplies the SDK pin and local feed, not the proposal.
cp global.json "$work/"
cp "$fixture/Rewards.slnx" "$work/repo/"
cp -R "$fixture/Before" "$fixture/Acceptance" "$fixture/.calor" "$work/repo/"
cd "$work/repo"
git init -q
git config user.name "First run"
git config user.email "fixture@example.invalid"
cat > "$work/NuGet.Config" <<EOF
<configuration>
  <packageSources><clear /><add key="local" value="feed" /></packageSources>
</configuration>
EOF
git add Before/*.cs* Acceptance/*.cs* Rewards.slnx .calor/obligations.json
git commit -qm 'Start with the C# rule'
dotnet build Rewards.slnx
dotnet run --project Acceptance --no-build

mkdir Kernel
calor convert Before/Eligibility.cs --validate -o "$work/Eligibility.calr"
cp Before/Eligibility.cs "$work/migration/"
calor migrate "$work/migration" --report "$work/evidence/migrate.json"
jq -e '.data.fileResults | length == 1 and .[0].outputWritten == true and .[0].losses == []' \
  "$work/evidence/migrate.json"
cmp "$work/Eligibility.calr" "$work/migration/Eligibility.calr"
cp "$work/Eligibility.calr" Kernel/
git apply "$fixture/contract.patch"
cat > Kernel/Kernel.csproj <<EOF
<Project Sdk="Microsoft.NET.Sdk;Calor.Sdk/$version">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
</Project>
EOF
calor ids sync Kernel --register Kernel/Eligibility.calr
dotnet sln Rewards.slnx remove Before/Before.csproj
dotnet sln Rewards.slnx add Kernel/Kernel.csproj
dotnet remove Acceptance reference Before/Before.csproj
dotnet add Acceptance reference Kernel/Kernel.csproj
git rm -q Before/Eligibility.cs Before/Before.csproj
dotnet build Rewards.slnx
dotnet run --project Acceptance --no-build
git add Kernel/Kernel.csproj Kernel/Eligibility.calr Kernel/.calor/ids.json Rewards.slnx Acceptance/Acceptance.csproj
git commit -qm 'Extract the native rule and add the postcondition'
git tag baseline
for change in widen body; do
  git switch -qc "$change" baseline
  git apply --unidiff-zero "$fixture/$change.patch"
  git commit -qm "$change" -- Kernel/Eligibility.calr
done
