#!/bin/bash
# Run Composit on the local DRM seat (laptop panel), muting the underlying VT
# while it runs. Exit with Ctrl+Alt+Fn (or the wm2 root menu's Exit) — the VT,
# including its keyboard, is restored on the way out, even if the compositor
# crashes. Extra arguments are passed through to Composit.
#
# Intended to be wrapped in a unit:
#   systemd-run --user --unit composit-local ~/Dev/composit/scripts/run-local.sh --theme wm2
set -u
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VT="/dev/$(cat /sys/class/tty/tty0/active)"

# Input-device ACLs do not survive reboots; grant them every launch. Without
# readable evdev nodes the compositor would take the display with no way to
# control or leave it.
sudo -n setfacl -m "u:$USER:rw" /dev/input/event* || { echo "[run-local] setfacl on /dev/input failed"; exit 1; }
for ev in /dev/input/event*; do
    [ -r "$ev" ] || { echo "[run-local] $ev still unreadable"; exit 1; }
done

sudo -n python3 "$DIR/scripts/vt-mode.py" "$VT" graphics || echo "[run-local] VT mute failed (no sudo?); continuing"
restore() { sudo -n python3 "$DIR/scripts/vt-mode.py" "$VT" text; }
trap restore EXIT

"$DIR/bin/Release/net10.0/Composit" "$@"
