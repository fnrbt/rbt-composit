#!/bin/bash
# Drive the Composit DE in the demo VM and collect evidence into
# /tmp/composit-demo/: host-side screenshots (the real virtio-gpu/SPICE
# framebuffer, via `virsh screenshot`) plus a services/backend report pulled
# from the live session.
#
#   ./scripts/vm/demo.sh run        # full scripted demo (screenshots + report)
#   ./scripts/vm/demo.sh shot NAME  # one screenshot
#   ./scripts/vm/demo.sh app CMD    # launch a Wayland client into the session
#   ./scripts/vm/demo.sh notify     # fire a notification (tests the toast path)
#   ./scripts/vm/demo.sh report     # backend + D-Bus services report
#   ./scripts/vm/demo.sh tc 'JSON'  # raw test-control command

set -uo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
. "$HERE/lib.sh"

OUTDIR="${OUTDIR:-/tmp/composit-demo}"
mkdir -p "$OUTDIR"
PPM="$OUTDIR/.frame.ppm"

# Wayland socket name inside the composit session (usually wayland-0).
wd() { vm_ssh 'ls /run/user/1000/wayland-* 2>/dev/null | grep -v lock | head -1 | xargs -r basename'; }

# Launch a Wayland client into Composit's session (same uid, shared socket).
app() {
    local cmd="$1" sock; sock="$(wd)"
    [ -n "$sock" ] || { warn "no wayland socket yet"; return 1; }
    vm_ssh "env XDG_RUNTIME_DIR=/run/user/1000 WAYLAND_DISPLAY=$sock setsid $cmd >/tmp/client.log 2>&1 &" || true
    log "launched: $cmd (WAYLAND_DISPLAY=$sock)"
}

# Send a line-JSON test-control command over the VM's loopback (real input path).
tc() {
    vm_ssh "exec 3<>/dev/tcp/127.0.0.1/9100 && printf '%s\n' '$1' >&3 && { head -c 2048 <&3 & sleep 0.3; kill %1 2>/dev/null; }" 2>/dev/null || true
}

shot() {
    local name="$1"
    local out="$OUTDIR/${name}.jpg"
    if VIRSH screenshot "$VM_NAME" "$PPM" >/dev/null 2>&1; then
        $SUDO chmod 0644 "$PPM" 2>/dev/null || true
        { magick "$PPM" -resize 1280x720 -quality 85 "$out" || convert "$PPM" -resize 1280x720 -quality 85 "$out"; } 2>/dev/null || cp "$PPM" "$out"
        log "screenshot → $out"
    else
        warn "virsh screenshot failed (is the VM running?)"
    fi
}

notify() {
    local sock; sock="$(wd)"
    vm_ssh "env XDG_RUNTIME_DIR=/run/user/1000 WAYLAND_DISPLAY=$sock DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/1000/bus notify-send 'Composit DE' 'Notification via org.freedesktop.Notifications'" || true
    log "sent notification"
}

report() {
    local rpt="$OUTDIR/report.txt"
    {
        echo "===== Composit display backend (proves CPU/software rendering) ====="
        vm_ssh "grep -iE 'GLES-direct scanout|dumb-buffer|DRM backend|Output:|Listening on|Headless' /tmp/composit.log | head -20"
        echo
        echo "===== Wayland globals advertised (count) ====="
        vm_ssh "grep -c 'registry.bind\\|Listening' /tmp/composit.log 2>/dev/null" || true
        echo
        echo "===== session-bus D-Bus services we own ====="
        vm_ssh "busctl --user list 2>/dev/null | grep -iE 'composit|portal|secret|StatusNotifier|Notifications|ScreenSaver' || echo '(none — session bus?)'"
        echo
        echo "===== portal interfaces on org.freedesktop.impl.portal.desktop.composit ====="
        vm_ssh "busctl --user introspect org.freedesktop.impl.portal.desktop.composit /org/freedesktop/portal/desktop 2>/dev/null | grep -i 'interface ' | grep -i portal || echo '(portal frontend not querying us)'"
        echo
        echo "===== system-bus services (RealtimeKit / polkit agent) ====="
        vm_ssh "busctl --system list 2>/dev/null | grep -iE 'RealtimeKit|PolicyKit' || echo '(none)'"
        echo
        echo "===== session init log (services that came up) ====="
        vm_ssh "grep -E '\\[session\\]|\\[init\\]' /tmp/composit.log | head -60"
    } | tee "$rpt"
    log "report → $rpt"
}

run() {
    IP="$(vm_ip)"; [ -n "$IP" ] || die "VM not running"
    log "demo sequence → $OUTDIR"
    sleep 1
    shot 01-desktop
    app foot;            sleep 3; shot 02-terminal
    app foot;            sleep 2; shot 03-two-terminals
    notify;              sleep 2; shot 04-notification
    # open the app launcher by clicking the panel's "Apps" button (top-left)
    tc '{"cmd":"click","args":{"x":25,"y":15}}' ; sleep 1
    shot 05-launcher
    report
    echo
    log "demo artifacts in $OUTDIR:"
    ls -1 "$OUTDIR"
}

cmd="${1:-run}"; shift || true
case "$cmd" in
    run)    run ;;
    shot)   shot "${1:-shot}" ;;
    app)    app "$*" ;;
    notify) notify ;;
    report) report ;;
    tc)     tc "$1" ;;
    *) die "usage: demo.sh {run|shot NAME|app CMD|notify|report|tc JSON}" ;;
esac
