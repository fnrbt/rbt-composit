#!/bin/bash
# One-time host setup for the Composit demo VM (Fedora host).
# Installs virtualization tooling, adds you to the libvirt group, and makes sure
# libvirtd + the default NAT network are up. Re-runnable.
#
#   ./scripts/vm/setup-host.sh
#
# NOTE: libvirt group membership only takes effect after you log out and back in
# (or `exec su - $USER`). Until then the other scripts fall back to sudo.

set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
. "$HERE/lib.sh"

log "installing virtualization packages (dnf)…"
sudo dnf install -y \
    libvirt virt-install virt-viewer qemu-kvm qemu-img cloud-utils \
    libvirt-daemon-config-network openssh-clients ImageMagick

log "enabling libvirtd…"
sudo systemctl enable --now libvirtd

log "adding $USER to the libvirt group…"
sudo usermod -aG libvirt "$USER" || true

log "ensuring the default NAT network is active…"
if ! sudo virsh --connect "$LIBVIRT_URI" net-info default >/dev/null 2>&1; then
    sudo virsh --connect "$LIBVIRT_URI" net-define /usr/share/libvirt/networks/default.xml || true
fi
sudo virsh --connect "$LIBVIRT_URI" net-start default 2>/dev/null || true
sudo virsh --connect "$LIBVIRT_URI" net-autostart default 2>/dev/null || true

log "generating an ssh key for the VM ($SSH_KEY)…"
if [ ! -f "$SSH_KEY" ]; then
    ssh-keygen -t ed25519 -N "" -f "$SSH_KEY"
fi

cat <<EOF

[vm] host setup done.
     If 'groups' does not list 'libvirt' yet, log out and back in (the VM
     scripts use sudo until then). Next:
       ./scripts/vm/create-vm.sh       # download image + boot the VM
       ./scripts/vm/deploy-composit.sh # build + install Composit into it
       ./scripts/vm/demo.sh            # drive the DE + grab screenshots
EOF
