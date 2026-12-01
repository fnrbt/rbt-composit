#!/usr/bin/env bash
# Build an isolated checkout using the package versions in the project files.
# Build diagnostics go to stderr; stdout is the resulting DLL path.
set -euo pipefail

case "$#:${1-}" in
    0:|1:--stage-only) ;;
    *) printf 'usage: %s [--stage-only]\n' "$0" >&2; exit 2 ;;
esac
checkout=$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
stage=$(mktemp -d /tmp/rbt-composit-build.XXXXXXXX)
printf 'Staging Rbt.Composit build in %s\n' "$stage" >&2

# Include working source changes but no adjacent checkouts or build products.
rsync -a --exclude='.git/' --exclude='bin/' --exclude='obj/' --exclude='artifacts/' \
    "$checkout/" "$stage/rbt-composit/"
if [[ ${1-} == --stage-only ]]; then
    printf '%s\n' "$stage"
    exit 0
fi

# Both compositor projects are in the same source directory; use project-specific
# artifact directories so their NuGet intermediates do not overwrite each other.
cd -- "$stage"
dotnet build rbt-composit/Rbt.Composit.fsproj -c Release --artifacts-path "$stage/artifacts" --nologo -m:4 -nr:false >&2
printf '%s\n' "$stage/artifacts/bin/Rbt.Composit/release/Rbt.Composit.dll"
