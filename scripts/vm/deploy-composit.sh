#!/bin/bash
# Build Composit self-contained (linux-x64) and install it into the demo VM,
# then relaunch it on the VM's console. Re-run after any code change.
#
#   ./scripts/vm/deploy-composit.sh
#
# No native ffmpeg helper is built/needed: the VM does local DRM scanout (no
# streaming), and the encoder only initializes when --ws-port/--stream-port is
# passed. Software GL (llvmpipe/kms_swrast) drives the compositing.

set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
. "$HERE/lib.sh"
REPO="$(cd "$HERE/../.." && pwd)"

IP="$(vm_ip)"; [ -n "$IP" ] || die "VM '$VM_NAME' has no IP — is it running? (create-vm.sh)"
log "VM at $IP"

log "publishing Rbt.Composit (self-contained linux-x64)…"
stage=$("$REPO/scripts/build-headless-local.sh" --stage-only)
trap 'rm -rf -- "$stage"' EXIT
PUB="$stage/publish"
dotnet publish "$stage/rbt-composit/Rbt.Composit.fsproj" -c Release -r linux-x64 --self-contained \
    --artifacts-path "$stage/artifacts" -o "$PUB" \
    -p:ErrorOnDuplicatePublishOutputFiles=false >/tmp/composit-publish.log 2>&1 \
    || { tail -30 /tmp/composit-publish.log; die "publish failed"; }
[ -x "$PUB/Rbt.Composit" ] || die "publish output missing $PUB/Rbt.Composit"

log "waiting for ssh…"
IP="$(wait_for_ssh 60)" || die "VM not reachable over ssh"

log "rsync → $VM_USER@$IP:composit/"
# Update the launcher too, including on VMs created before the executable rename.
rsync -az --delete --exclude '*.pdb' \
    -e "ssh -o StrictHostKeyChecking=no -i $SSH_KEY" \
    "$PUB/" "$HERE/run-vm.sh" "$VM_USER@$IP:composit/"
vm_ssh "chmod +x ~/composit/Rbt.Composit ~/composit/run-vm.sh"

log "installing portal descriptors (xdg-desktop-portal routing)…"
vm_scp "$REPO/config/composit.portal" "$VM_USER@$IP:/tmp/composit.portal"
vm_scp "$REPO/config/composit-portals.conf" "$VM_USER@$IP:/tmp/composit-portals.conf"
vm_ssh '
  mkdir -p ~/.local/share/xdg-desktop-portal/portals ~/.config/xdg-desktop-portal
  cp /tmp/composit.portal       ~/.local/share/xdg-desktop-portal/portals/composit.portal
  cp /tmp/composit-portals.conf ~/.config/xdg-desktop-portal/composit-portals.conf
'

log "relaunching Composit on the VM console (restart autologin on tty1)…"
vm_ssh "sudo systemctl restart getty@tty1"
sleep 3
log "done. Composit log: ssh $VM_USER@$IP 'tail -f /tmp/composit.log'"
log "watch the desktop:  virt-viewer --connect $LIBVIRT_URI $VM_NAME"
log "or grab a frame:    ./scripts/vm/demo.sh shot"
