#!/usr/bin/env bash
# Build the release archive and wrap it in a NuGet package.
set -euo pipefail
root=$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
version=${1:?usage: bash scripts/pack-release.sh VERSION OUTPUT_DIR}
out=${2:?usage: bash scripts/pack-release.sh VERSION OUTPUT_DIR}
out=$(mkdir -p -- "$out" && CDPATH= cd -- "$out" && pwd -P)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
archive=$(bash "$root/scripts/build-release.sh" "$version" "$work")
dotnet pack "$root/.forge/Rbt.Composit.LinuxX64.csproj" -c Release \
    --artifacts-path "$work/artifacts" -o "$out" \
    -p:ReleaseArchive="$archive" -p:PackageVersion="${version#v}" \
    -p:Version="${version#v}" >&2
printf '%s\n' "$out/Rbt.Composit.LinuxX64.${version#v}.nupkg"
