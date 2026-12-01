#!/bin/bash
# Run Composit on the local DRM seat (laptop panel), muting the underlying VT
# while it runs. Extra arguments are passed through to Composit.
#
# With a logind session (the normal case: a login on its own VT) the compositor
# takes control of the session and logind opens /dev/dri + /dev/input for it — no
# ACLs needed — and Ctrl+Alt+Fn switches VT for real. The setfacl/vt-mode steps
# below only matter on the fallback path (no logind, or a session we may not
# control), where the compositor opens the device nodes itself and Ctrl+Alt+Fn
# exits instead of switching; they are best-effort so the logind path still runs
# on a machine without passwordless sudo.
#
# Intended to be wrapped in a unit:
#   systemd-run --user --unit composit-local ~/Dev/rbt-composit/scripts/run-local.sh --theme wm2
set -u
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VT="/dev/$(cat /sys/class/tty/tty0/active)"

# Fallback-path ACLs: logind already grants them to the active session, and on the
# logind path the compositor never opens these nodes itself.
sudo -n setfacl -m "u:$USER:rw" /dev/input/event* 2>/dev/null \
    || echo "[run-local] setfacl on /dev/input skipped (no sudo) — needs the logind path"

# Keep the console from drawing over our scanout and from swallowing keystrokes.
# The compositor does the same on its own tty (KD_GRAPHICS + K_OFF); this covers
# the VT it was launched from when those differ.
sudo -n python3 "$DIR/scripts/vt-mode.py" "$VT" graphics 2>/dev/null \
    || echo "[run-local] VT mute skipped (no sudo)"
restore() { sudo -n python3 "$DIR/scripts/vt-mode.py" "$VT" text 2>/dev/null; }
trap restore EXIT

"${COMPOSIT_EXE:-$DIR/bin/Release/net10.0/Rbt.Composit}" "$@"
