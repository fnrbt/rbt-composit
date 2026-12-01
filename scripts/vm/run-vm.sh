#!/bin/bash
# Launch the compositor on the VM's virtio-gpu seat, software-rendered.
set -u
export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}"
export XDG_CURRENT_DESKTOP=composit
export COMPOSIT_SPAWN_NATIVE=1          # panel launches apps as native procs
export LIBGL_ALWAYS_SOFTWARE=1          # llvmpipe / kms_swrast (no host GPU)
if [ ! -x "$HOME/composit/Rbt.Composit" ]; then
  echo "Rbt.Composit is not deployed yet — run scripts/vm/deploy-composit.sh on the host."
  exec bash
fi
for _ in $(seq 1 30); do [ -e /dev/dri/card0 ] && break; sleep 0.5; done
sudo -n setfacl -m u:"$USER":rw /dev/dri/card0 /dev/input/event* 2>/dev/null || true
cd "$HOME/composit"
exec ./Rbt.Composit --session --theme wm2 --test-control-port 9100 >/tmp/composit.log 2>&1
