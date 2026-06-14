#!/bin/bash
# Create (or recreate) the Composit demo VM. We do NOT use cloud-init (its guest
# networking is flaky); instead the image is customized OFFLINE with
# virt-customize (libguestfs) — packages, user, ssh key, autologin on tty1, the
# launch script, and a baked systemd-networkd DHCP config. Boot is then fully
# provisioned and the guest gets an IP reliably. Idempotent.
#
#   ./scripts/vm/create-vm.sh
#
# Watch it:  virt-viewer --connect qemu:///system composit-demo
# Deploy Composit into it:  ./scripts/vm/deploy-composit.sh

set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
. "$HERE/lib.sh"

QEMU_IMG=/usr/bin/qemu-img
[ -x "$QEMU_IMG" ] || die "qemu-img not found at $QEMU_IMG (run setup-host.sh)"
command -v virt-customize >/dev/null || die "virt-customize missing (dnf install guestfs-tools)"
command -v virt-install   >/dev/null || die "virt-install missing (dnf install virt-install)"
[ -f "$SSH_KEY.pub" ] || die "ssh key $SSH_KEY.pub missing (run setup-host.sh)"

mkdir -p "$CACHE_DIR"
BASE_IMG="$CACHE_DIR/$(basename "$IMG_URL")"

# --- 1. base image ----------------------------------------------------------
if [ ! -s "$BASE_IMG" ]; then
    log "downloading base image → $BASE_IMG"
    curl -fSL --retry 3 -C - -o "$BASE_IMG" "$IMG_URL"
else
    log "base image cached ($BASE_IMG)"
fi

# --- 2. config fragments uploaded into the guest ----------------------------
NETCFG="$CACHE_DIR/20-dhcp.network"
cat > "$NETCFG" <<'EOF'
[Match]
Name=en* eth*

[Network]
DHCP=yes
EOF

AUTOLOGIN="$CACHE_DIR/autologin.conf"
cat > "$AUTOLOGIN" <<EOF
[Service]
ExecStart=
ExecStart=-/sbin/agetty --autologin $VM_USER --noclear %I \$TERM
EOF

BASHPROFILE="$CACHE_DIR/bash_profile"
cat > "$BASHPROFILE" <<'EOF'
# On the console (tty1), become the Composit desktop after autologin.
if [ "$(tty)" = "/dev/tty1" ] && [ -x "$HOME/composit/run-vm.sh" ]; then
  exec "$HOME/composit/run-vm.sh"
fi
EOF

RTKIT="$CACHE_DIR/rtkit.conf"
cat > "$RTKIT" <<EOF
<!DOCTYPE busconfig PUBLIC "-//freedesktop//DTD D-BUS Bus Configuration 1.0//EN" "http://www.freedesktop.org/standards/dbus/1.0/busconfig.dtd">
<busconfig>
  <policy user="$VM_USER">
    <allow own="org.freedesktop.RealtimeKit1"/>
  </policy>
  <policy context="default">
    <allow send_destination="org.freedesktop.RealtimeKit1"/>
    <allow receive_sender="org.freedesktop.RealtimeKit1"/>
  </policy>
</busconfig>
EOF

RUNVM="$CACHE_DIR/run-vm.sh"
cat > "$RUNVM" <<'EOF'
#!/bin/bash
# Launch Composit on the VM's virtio-gpu seat, software-rendered.
set -u
export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}"
export XDG_CURRENT_DESKTOP=composit
export COMPOSIT_SPAWN_NATIVE=1          # panel launches apps as native procs
export LIBGL_ALWAYS_SOFTWARE=1          # llvmpipe / kms_swrast (no host GPU)
if [ ! -x "$HOME/composit/Composit" ]; then
  echo "Composit is not deployed yet — run scripts/vm/deploy-composit.sh on the host."
  exec bash
fi
for _ in $(seq 1 30); do [ -e /dev/dri/card0 ] && break; sleep 0.5; done
sudo -n setfacl -m u:"$USER":rw /dev/dri/card0 /dev/input/event* 2>/dev/null || true
cd "$HOME/composit"
exec ./Composit --session --theme wm2 --test-control-port 9100 >/tmp/composit.log 2>&1
EOF

# --- 3. (re)create the domain + provision the disk OFFLINE -------------------
if VIRSH dominfo "$VM_NAME" >/dev/null 2>&1; then
    warn "VM '$VM_NAME' exists — destroying and recreating"
    VIRSH destroy "$VM_NAME" 2>/dev/null || true
    VIRSH undefine "$VM_NAME" --nvram --remove-all-storage 2>/dev/null \
      || VIRSH undefine "$VM_NAME" --nvram 2>/dev/null || true
fi

DISK_IMG="$POOL_DIR/${VM_NAME}.qcow2"
log "provisioning disk ($VM_DISK_GB GB) in $POOL_DIR"
$POOL_SUDO cp "$BASE_IMG" "$DISK_IMG"
$POOL_SUDO "$QEMU_IMG" resize "$DISK_IMG" "${VM_DISK_GB}G"

log "customizing image offline (virt-customize): packages, user, networkd, autologin…"
$POOL_SUDO virt-customize -a "$DISK_IMG" \
    --hostname "$VM_NAME" \
    --run-command 'touch /etc/cloud/cloud-init.disabled || true' \
    --install linux-image-amd64,foot,dbus-user-session,polkitd,xdg-desktop-portal,xdg-user-dirs,libdrm2,libgbm1,libegl1,libgles2,libegl-mesa0,libgl1-mesa-dri,libglx-mesa0,libinput10,libxkbcommon0,libicu72,libssl3,fonts-dejavu-core,fontconfig,xfonts-100dpi,xfonts-75dpi,acl,rsync,libnotify-bin,openssh-server \
    --run-command "apt-get purge -y 'linux-image-*cloud*' || true" \
    --run-command 'update-grub' \
    --run-command "useradd -m -s /bin/bash -G sudo,video,input,render $VM_USER 2>/dev/null || true" \
    --password "$VM_USER:password:$VM_PASS" \
    --password "root:password:$VM_PASS" \
    --write "/etc/sudoers.d/$VM_USER:$VM_USER ALL=(ALL) NOPASSWD:ALL" \
    --run-command "install -d -m700 -o $VM_USER -g $VM_USER /home/$VM_USER/.ssh" \
    --upload "$SSH_KEY.pub:/home/$VM_USER/.ssh/authorized_keys" \
    --upload "$NETCFG:/etc/systemd/network/20-dhcp.network" \
    --run-command 'systemctl enable systemd-networkd systemd-resolved ssh.service' \
    --run-command 'ssh-keygen -A' \
    --run-command 'ln -sf /run/systemd/resolve/stub-resolv.conf /etc/resolv.conf' \
    --upload "$RTKIT:/etc/dbus-1/system.d/org.freedesktop.RealtimeKit1.conf" \
    --mkdir "/etc/systemd/system/getty@tty1.service.d" \
    --upload "$AUTOLOGIN:/etc/systemd/system/getty@tty1.service.d/autologin.conf" \
    --upload "$BASHPROFILE:/home/$VM_USER/.bash_profile" \
    --mkdir "/home/$VM_USER/composit" \
    --upload "$RUNVM:/home/$VM_USER/composit/run-vm.sh" \
    --run-command "chmod +x /home/$VM_USER/composit/run-vm.sh" \
    --run-command "chown -R $VM_USER:$VM_USER /home/$VM_USER"

log "virt-install $VM_NAME (${VM_VCPUS} vCPU, ${VM_RAM} MiB, virtio-gpu/SPICE)"
$SUDO virt-install \
    --connect "$LIBVIRT_URI" \
    --name "$VM_NAME" \
    --memory "$VM_RAM" \
    --vcpus "$VM_VCPUS" \
    --cpu host-passthrough \
    --import \
    --disk "path=$DISK_IMG,format=qcow2,bus=virtio" \
    --os-variant "$OS_VARIANT" \
    --network network=default,model=virtio \
    --graphics spice,listen=none \
    --video model=virtio \
    --channel spicevmc \
    --rng /dev/urandom \
    --noautoconsole

log "waiting for the VM to boot + DHCP + come up on ssh…"
if IP="$(wait_for_ssh 150)"; then
    log "VM is up at $IP (user: $VM_USER)"
    cat <<EOF

[vm] created.  Watch the screen:
       virt-viewer --connect $LIBVIRT_URI $VM_NAME
     Deploy Composit into it:
       ./scripts/vm/deploy-composit.sh
EOF
else
    warn "VM did not become reachable. Check: virt-viewer --connect $LIBVIRT_URI $VM_NAME"
    exit 1
fi
