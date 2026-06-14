#!/bin/bash
# Shared config + helpers for the Composit demo-VM scripts.
# Source this from the other scripts: . "$(dirname "$0")/lib.sh"

set -euo pipefail

# --- tunables (override via env) --------------------------------------------
VM_NAME="${VM_NAME:-composit-demo}"
VM_RAM="${VM_RAM:-4096}"          # MiB
VM_VCPUS="${VM_VCPUS:-4}"
VM_DISK_GB="${VM_DISK_GB:-20}"
VM_USER="${VM_USER:-composit}"
VM_PASS="${VM_PASS:-composit}"    # console fallback password (ssh uses your key)

# Debian 12 "genericcloud" — small, stable URL, glibc, apt. Works with .NET
# self-contained linux-x64 and Mesa software GL (kms_swrast) on virtio-gpu.
IMG_URL="${IMG_URL:-https://cloud.debian.org/images/cloud/bookworm/latest/debian-12-genericcloud-amd64.qcow2}"
OS_VARIANT="${OS_VARIANT:-debian12}"

CACHE_DIR="${CACHE_DIR:-$HOME/.cache/composit-vm}"
POOL_DIR="${POOL_DIR:-/var/lib/libvirt/images}"   # default libvirt pool (right SELinux ctx)
LIBVIRT_URI="${LIBVIRT_URI:-qemu:///system}"

SSH_KEY="${SSH_KEY:-$HOME/.ssh/id_ed25519}"

# --- privilege --------------------------------------------------------------
# Use sudo for virsh/virt-install unless we're actually in the libvirt group
# (polkit may let `virsh` connect without sudo, but writing the disk pool under
# /var/lib/libvirt/images always needs root, so key off real group membership).
# Group membership only takes effect after a re-login; until then, sudo.
if id -nG 2>/dev/null | tr ' ' '\n' | grep -qx libvirt; then
    SUDO=""
else
    SUDO="sudo"
fi
VIRSH() { $SUDO virsh --connect "$LIBVIRT_URI" "$@"; }
# Writes into the system image pool always need root (root-owned pool dir),
# regardless of libvirt group membership.
POOL_SUDO="sudo"

log()  { printf '\033[1;36m[vm]\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33m[vm]\033[0m %s\n' "$*" >&2; }
die()  { printf '\033[1;31m[vm]\033[0m %s\n' "$*" >&2; exit 1; }

# IPv4 of the VM on the default NAT network (empty until it gets a lease).
vm_ip() {
    VIRSH domifaddr "$VM_NAME" 2>/dev/null \
        | awk '/ipv4/ {print $4}' | cut -d/ -f1 | head -1
}

# Block until the VM has an IP and accepts ssh (returns the IP).
wait_for_ssh() {
    local ip="" tries="${1:-90}"
    for _ in $(seq 1 "$tries"); do
        ip="$(vm_ip)"
        if [ -n "$ip" ] && ssh -o BatchMode=yes -o StrictHostKeyChecking=no \
              -o ConnectTimeout=3 -i "$SSH_KEY" "$VM_USER@$ip" true 2>/dev/null; then
            echo "$ip"; return 0
        fi
        sleep 2
    done
    return 1
}

# ssh / scp into the VM as the composit user.
vm_ssh() { ssh -o StrictHostKeyChecking=no -i "$SSH_KEY" "$VM_USER@$(vm_ip)" "$@"; }
vm_scp() { scp -o StrictHostKeyChecking=no -i "$SSH_KEY" "$@"; }
