# Composit demo VM

A repeatable libvirt VM that runs Composit as a full **CPU-rendered** desktop
(software GL on virtio-gpu — no host GPU), so you can exercise every DE feature
in a throwaway machine and watch it in `virt-viewer`.

```
scripts/vm/
  setup-host.sh        # one-time: install virt tooling, libvirt group, NAT net, ssh key
  create-vm.sh         # download Debian cloud image, customize it OFFLINE, boot the VM
  deploy-composit.sh   # publish self-contained build, rsync in, relaunch on tty1
  demo.sh              # drive the DE + collect screenshots/report into /tmp/composit-demo
  lib.sh               # shared config + helpers (sourced by the others)
```

> **No cloud-init.** Its guest networking is unreliable, so `create-vm.sh`
> customizes the image **offline** with `virt-customize` (libguestfs): it bakes
> in the packages, the user + ssh key, autologin on tty1, the launch script, and
> a plain `systemd-networkd` DHCP config. The VM boots fully provisioned and gets
> an IP without any first-boot network dance.

## Quick start

```bash
./scripts/vm/setup-host.sh        # once per machine (then log out/in for the libvirt group)
./scripts/vm/create-vm.sh         # ~3–6 min first time (image download + apt)
./scripts/vm/deploy-composit.sh   # build + install Composit, launch it
virt-viewer --connect qemu:///system composit-demo   # watch the desktop
./scripts/vm/demo.sh run          # scripted demo → /tmp/composit-demo/*.jpg + report.txt
```

Iterate after a code change: just re-run `./scripts/vm/deploy-composit.sh` (it
republishes, rsyncs, and restarts Composit on the VM console).

## How it works

- **Image**: Debian 12 `genericcloud` (stable `latest/` URL, small, glibc, apt).
  Overridable via `IMG_URL` / `OS_VARIANT` in `lib.sh`.
- **Display**: the VM has a **virtio-gpu** + SPICE. Inside the guest that's
  `/dev/dri/card0` (KMS). Composit takes DRM master, mode-sets, and scans out;
  the framebuffer is what SPICE/virt-viewer shows. `virsh screenshot` grabs it
  host-side (that's what `demo.sh shot` uses).
- **Kernel**: Debian's `cloud` kernel ships **without the `virtio_gpu` DRM
  module** (cloud servers are headless), so there'd be no `/dev/dri` and Composit
  would fall back to headless. `create-vm.sh` therefore installs the generic
  `linux-image-amd64` and purges the cloud kernel, so virtio-gpu KMS is present.
- **CPU rendering**: there is no host GPU, so `LIBGL_ALWAYS_SOFTWARE=1` forces
  Mesa's software GL (`kms_swrast`/llvmpipe). Composit's EGL initializes against
  it → its normal GLES-direct scanout path runs, **rendered on the CPU**. If EGL
  can't init at all, Composit falls back to its CPU dumb-buffer path. Confirm
  which path you got in `/tmp/composit.log` (`GLES-direct scanout enabled` vs
  `CPU dumb-buffer`). No NVENC/VAAPI/ffmpeg helper is built — encoding only
  initializes with `--ws-port`/`--stream-port`, which the VM doesn't use.
  To force the **native CPU dumb-buffer** path explicitly (no GL at all —
  renderer rasterizes the scene on the CPU and mode-sets it directly, distinct
  from the software-GL path), set `COMPOSIT_NO_EGL=1` (add `export
  COMPOSIT_NO_EGL=1` to `~/composit/run-vm.sh`, then
  `sudo systemctl restart getty@tty1`); the log then shows
  `Mode: DRM (real display, CPU dumb buffer)`.
- **Launch**: `virt-customize` sets autologin on **tty1**; the user's
  `.bash_profile` execs `~/composit/run-vm.sh`, which runs
  `Rbt.Composit --session --theme wm2 --test-control-port 9100`. `--session` brings
  up all the D-Bus services; `COMPOSIT_SPAWN_NATIVE=1` makes the in-DE launcher
  spawn apps as native processes (instead of the AI-server `docker exec`).
- **Apps**: launched into the session over ssh (same uid → shared
  `/run/user/1000/wayland-0`) or from the panel. `foot` is preinstalled.
- **Networking**: the default libvirt NAT (`192.168.122.0/24`); the VM gets a
  lease and you ssh in with the key from `setup-host.sh`.

## Tunables (env, see `lib.sh`)

`VM_NAME` `VM_RAM` `VM_VCPUS` `VM_DISK_GB` `VM_USER` `VM_PASS` `IMG_URL`
`OS_VARIANT` `CACHE_DIR` `SSH_KEY`. e.g. `VM_RAM=6144 VM_VCPUS=6 ./scripts/vm/create-vm.sh`.

## What the demo exercises (DE features/integrations)

`demo.sh run` produces screenshots + `report.txt`. Coverage:

| Feature | How it shows up |
| --- | --- |
| CPU compositing | desktop + client windows render at all; backend line in the log |
| Panel / wm2 theme | `01-desktop.jpg` |
| Client window mgmt + compositing | `foot` terminals (`02`,`03`); Super+arrow tiling |
| App launcher (native spawn) | `05-launcher.jpg` (Super+E) |
| Notifications service + toasts | `notify-send` → `04-notification.jpg` |
| D-Bus services | `report.txt`: Notifications, secrets, StatusNotifierWatcher, the portal impls (incl. Trash/Wallpaper/Background/GlobalShortcuts/Notification), ScreenSaver/Inhibit |
| System bus | `report.txt`: RealtimeKit1, polkit agent |
| Wayland protocols | 35 globals advertised (incl. keyboard-shortcuts-inhibit, content-type, tearing-control, xdg-toplevel-icon, pointer-gestures) |

Manual things worth trying live in `virt-viewer`:

- **Portals**: install a GTK app in the VM (`sudo apt install gnome-text-editor`)
  and use its Open dialog → our FileChooser portal (builtin picker).
- **Keyring**: `sudo apt install libsecret-tools` then
  `secret-tool store --label=x a b` → our Secret Service (it'll prompt to unlock).
- **Trash portal**: any GIO `g_file_trash` (e.g. a file manager delete) →
  `org.freedesktop.impl.portal.Trash` → `~/.local/share/Trash`.
- **keyboard-shortcuts-inhibit**: a nested compositor / VM viewer window grabs
  Super/Alt-Tab while focused (the other keybinds stop firing).

## Teardown

```bash
sudo virsh --connect qemu:///system destroy composit-demo
sudo virsh --connect qemu:///system undefine composit-demo --remove-all-storage
```

## Troubleshooting

- **Black screen / no desktop**: `ssh composit@<ip> 'cat /tmp/composit.log'`.
  Look for the DRM backend line. If it says headless, `/dev/dri/card0` wasn't
  available (check the VM really has `--video model=virtio`).
- **No window when launching apps**: confirm the socket —
  `ssh composit@<ip> 'ls /run/user/1000/'` should show `wayland-0`.
- **`virsh` asks for a password / permission denied**: you're not in the
  `libvirt` group yet — log out/in, or the scripts will use `sudo` automatically.
- **VM has no IP**: `sudo virsh net-start default`, then recreate.
