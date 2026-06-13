# Composit - F# Wayland Compositor

## Running locally on the laptop panel (DRM seat)

```bash
dotnet build -c Release
sudo systemctl stop gdm
sudo chvt 3   # IMPORTANT: after gdm stops the active VT is gdm's empty tty1; logind only
              # grants /dev/dri ACLs to the session on the *active* VT — switch to the
              # VT your login session is on (check `loginctl list-sessions`)
sudo setfacl -m u:$USER:rw /dev/input/event*   # compositor opens evdev directly
systemctl --user reset-failed composit-local 2>/dev/null
systemd-run --user --unit composit-local \
  -p StandardOutput=file:/tmp/composit-local.log -p StandardError=file:/tmp/composit-local.log \
  --working-directory=$HOME/Dev/composit \
  $HOME/Dev/composit/scripts/run-local.sh --theme wm2 --test-control-port 9100
systemd-run --user --unit composit-foot -E WAYLAND_DISPLAY=wayland-0 -E XDG_RUNTIME_DIR=/run/user/1000 foot
```

- `scripts/run-local.sh` mutes the VT (KD_GRAPHICS + keyboard K_OFF via sudo) so keystrokes
  don't leak into the shell/Claude session underneath, and restores it on exit (even on crash).
- **Exit with Ctrl+Alt+F1..F12** (handled in `dispatchKey`, local DRM only) or the wm2 root
  menu's Exit — the compositor drops DRM master and the console comes back.
- Drive it remotely via the test-control port (line-JSON over TCP):
  `printf '{"cmd":"screenshot","args":{"path":"/tmp/s.png"}}\n' | ncat -w3 127.0.0.1 9100`
  (`mousedown`/`mouseup`/`keypress` go through the real input path; `click` only reaches
  Wayland clients, not builtin windows).

## AI Server Deployment

The AI server (`ssh ai`, user `will`) has different FFmpeg library versions than the build machine, so `libcomposit_ffmpeg.so` must be compiled on the target.

### Deploy

```bash
# Build
dotnet publish -c Release -r linux-x64 --self-contained

# Sync (exclude the native helper - it must be built on target)
rsync -az --exclude '*.pdb' --exclude 'publish/' --exclude 'libcomposit_ffmpeg.so' bin/Release/net10.0/linux-x64/ ai:~/composit/

# Recompile native FFmpeg helper on AI server (links against server's libswscale.so.7)
ssh ai 'cc -shared -o ~/composit/libcomposit_ffmpeg.so -fPIC ~/composit/src/ffmpeg_helpers.c -lavcodec -lavutil -lswscale'
```

### Run

Composit runs as a systemd user service with auto-restart:

```bash
# Restart after deploy (container restart refreshes the bind-mounted Wayland socket)
ssh ai 'systemctl --user restart composit && cd ~/composit/wayland-client && docker compose restart apps'

# Launch a Wayland client
ssh ai 'docker exec -d wayland-client-apps-1 foot'

# Check status / logs
ssh ai 'systemctl --user status composit'
ssh ai 'tail -f /tmp/composit.log'
```

The service unit is at `~/.config/systemd/user/composit.service`. Linger is enabled so it starts at boot without login.

### Web client via Wand

The desktop viewer is served at `https://tools.magicdoor.io/desktop` through Wand's YARP reverse proxy.

- HTML: `web/index.html` is copied to `~/wand/deploy/core/desktop.html`
- YARP proxies `/desktop/ws` → `http://host.docker.internal:9001/ws`
- Wand caches the HTML at startup, so restart after updating:

```bash
cp web/index.html ~/Dev/wand/Wand.Core/desktop.html
scp ~/Dev/wand/Wand.Core/desktop.html ai:~/wand/deploy/core/desktop.html
ssh ai 'cd ~/wand && docker compose restart core'
```

## Screenshots

Never read raw compositor PNGs directly with the Read tool — they are too large and will kill the conversation irrecoverably. Always resize remote screenshots to max 1280x720 JPEG before reading:

```bash
scp ai:/tmp/composit-screenshot.png /tmp/composit-screenshot.png
convert /tmp/composit-screenshot.png -resize 1280x720 -quality 85 /tmp/composit-screenshot.jpg
# Now safe to read /tmp/composit-screenshot.jpg
```

## Architecture

- **Encoder**: H.264, tried in order: NVENC GL-direct (zero-copy from the compositing FBO) → NVENC/CUDA → h264_vaapi (Intel iGPU, via `composit_vaapi_*` helpers in `src/ffmpeg_helpers.c`) → libx264/FFmpeg CPU fallback. `COMPOSIT_ENCODER=nvenc|vaapi|cpu` forces one for testing. All output Annex B.
- **Display backends**: DRM/KMS with GLES-direct scanout (GBM surface + EGL context shared with the compositing GL backend; first frame mode-sets, then async page flips with completion events on the event loop), falling back to CPU dumb-buffer mode-setting if EGL fails, falling back to headless if no DRM master/connector. `--headless` forces headless.
- **DRM testing**: `Composit --qemu-drm-test` boots an Alpine VM (virtio-gpu, kms_swrast GLES) and verifies real scanout via QMP screendumps in `qemu-work/screenshots/`. Needs `dotnet publish -c Release -r linux-musl-x64 --self-contained -o publish-musl -p:ErrorOnDuplicatePublishOutputFiles=false` first.
- **Streaming**: WebSocket server on port 9001, binary frames with 6-byte header (type, keyframe flag, timestamp) + NAL data
- **Web client**: Converts Annex B → AVCC format in JS, uses WebCodecs `avc1` decoder with AVCDecoderConfigurationRecord built from SPS/PPS
- **Wayland socket**: `/run/user/1002/wayland-0`, shared with containers via volume mount
