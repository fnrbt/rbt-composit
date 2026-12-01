#!/usr/bin/env bash
# Rebuild the working Rbt.Composit checkout with pinned local dependency revisions.
# Build diagnostics go to stderr; stdout is the resulting DLL path.
set -euo pipefail

case "$#:${1-}" in
    0:|1:--stage-only) ;;
    *) printf 'usage: %s [--stage-only]\n' "$0" >&2; exit 2 ;;
esac
checkout=$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
workspace=$(dirname -- "$checkout")
stage=$(mktemp -d /tmp/rbt-composit-build.XXXXXXXX)
printf 'Staging Rbt.Composit build in %s\n' "$stage" >&2

# Stage the compositor checkout, including uncommitted source changes. Keep the
# historical sibling directory names and pinned revisions for its dependencies.
rsync -a --exclude='.git/' --exclude='bin/' --exclude='obj/' --exclude='artifacts/' \
    "$checkout/" "$stage/rbt-composit/"
while read -r repo directory revision; do
    mkdir -- "$stage/$directory"
    git -C "$workspace/$repo" archive "$revision" | tar -x -C "$stage/$directory"
done <<'REVISIONS'
rbt-renderer    renderer    19637d4ef9bba81620dd2b98eaca5796e054479f
rbt-widgets     widgets     1a59bb554d51d3c51d530defbfba4ed37fc89ea1
rbt-dbus        dbus        996ef83a19a5ff717bf6aa2610f058e11b4c0440
rbt-freedesktop freedesktop 9f4ce50e43bf749efb25e8319ce01b59eda08d70
rbt-wayland     wayland     230e22bf196ba7e6f777da4838af2bdd510b4403
event_loop      event_loop  da55930250054301d3eece23df61d1281ca21584
rbt-text        text        d9b271a4f561a982e892ed415449ab8f01ba4ac1
rbt-pdf         pdf         c10ddc0dc68de6b153255e65415cf0f6752190a4
sfu             sfu         6f5923213ed2a3f580a26da9a72438a5f4d1373e
REVISIONS
if [[ ${1-} == --stage-only ]]; then
    printf '%s\n' "$stage"
    exit 0
fi

# Both compositor projects are in the same source directory; use project-specific
# artifact directories so their NuGet intermediates do not overwrite each other.
cd -- "$stage"
dotnet build rbt-composit/Rbt.Composit.fsproj -c Release --artifacts-path "$stage/artifacts" --nologo -m:4 -nr:false >&2
printf '%s\n' "$stage/artifacts/bin/Rbt.Composit/release/Rbt.Composit.dll"
