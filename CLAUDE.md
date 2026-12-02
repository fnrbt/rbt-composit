# Rbt.Composit - F# Wayland Compositor

## Building with Forge packages

From the checkout, `dll=$(scripts/build-headless-local.sh)` stages just this repository
in `/tmp`, restores the versioned Forge NuGet packages, builds `Rbt.Composit.fsproj`
in Release, and prints the path to `Rbt.Composit.dll`. No sibling checkouts are required.
Use `dotnet "$dll" --headless` or `scripts/record-wisp.py --composit "$dll"`. Add `--software-render` to a headless run to select the CPU rasterizer instead of probing EGL.
Headless regression gates (isolated runtime directories; do not point them at a live desktop):

```sh
python3 tests/run-headless.py "$dll" test_client.py test_input.py test_shm_client.py test_full_client.py test_wayland_transport.py tests/session_lock_client.py
python3 test_multiclient_acceptance.py "$dll"
python3 test_surface_transitions.py "$dll"
```

Test-control window IDs returned by `get_windows` are stable compositor IDs, not list indices. `get_state.frameCount` counts composites, not protocol requests or encoded video frames. Screenshots capture the last composited frame.

Recording (headless output): `startrecord {"path": "/tmp/demo.mp4", "fps": 30, "x": 0, "y": 0, "width": 960, "height": 620, "quality": 16}` starts an encoder session of its own (only `path` is required; fps defaults to 30, the region to the whole output, quality to 16), independent of any live stream: constant quality (x264 crf / NVENC vbr+cq / VAAPI CQP, 0-51, lower is better), a keyframe every 2 s, no B-frames, same NVENC → VAAPI → x264 order and `COMPOSIT_ENCODER` override as streaming (NVENC here is FFmpeg's `h264_nvenc` fed from system memory). Width/height are rounded down to even. Frames are emitted at a constant rate by wall clock, repeating the last image when nothing was composited. `stoprecord` returns `{path, frames, durationMs}` once the file is finalized: the Annex B stream is remuxed with `ffmpeg -c copy -movflags +faststart` (so the `ffmpeg` CLI must be on PATH; a `.h264` path keeps the raw stream). `scripts/record-wisp.py --encoder-record [--record-fps N] [--record-region X,Y,W,H] [--record-quality Q]` uses these instead of its 10 fps screenshot loop.

For a different build, `stage=$(scripts/build-headless-local.sh --stage-only)`
prints the workspace path instead. Build from `$stage/rbt-composit` and use
`--artifacts-path "$stage/artifacts"` to isolate the two projects' intermediates.

For Docker, run `COMPOSIT_BUILD_CONTEXT=$(scripts/build-headless-local.sh --stage-only) docker compose up --build`.
Both builds need read access to the Forge NuGet registry for the Rbt renderer packages.
Compose mounts `~/.nuget/NuGet/NuGet.Config` only during the build; set `COMPOSIT_NUGET_CONFIG`
to use a different build credential. Do not copy credentials into the staged checkout.

## Linux release archive

Build with `bash scripts/build-release.sh v1.0.0 /path/to/output`. The build
requires the .NET 10 SDK, a C compiler, pkg-config, and FFmpeg development
packages for libavcodec, libavutil and libswscale. The archive contains a
self-contained linux-x64 executable, the streaming helper and Noto Sans font.
For a NuGet-distributable archive, run
`bash scripts/pack-release.sh v1.0.0 /path/to/output`; the
`Rbt.Composit.LinuxX64` package contains the tarball under `tools/`. Extract
the tarball from the package before running it.
Extract it and run `./Rbt.Composit` from a logind-controlled VT, or use
`./Rbt.Composit --headless --software-render` for a software-rendered server.
No .NET runtime installation is needed. Linux system libraries are still
required: libc, libstdc++, libgcc, ICU/globalization dependencies as applicable,
libdrm, libgbm, EGL/Mesa, libinput and libudev for a DRM seat; streaming also
requires FFmpeg libraries matching the build and libopus. Hardware encoding,
Xwayland and desktop integration require their respective system components.

## Running locally on the laptop panel (DRM seat)

The compositor takes control of its **logind session** (`src/Logind.fs`): logind opens
/dev/dri + /dev/input for it (`Session.TakeDevice`), holds DRM master on its behalf, and
coordinates VT switching. So the one thing that matters is *which session it runs in* —
`TakeControl` fails if something else (mutter/gdm) already controls that session.

**Log in on a free VT and run it from there** (Ctrl+Alt+F3 → agetty login gives you a
session of your own on tty3, with its own `XDG_SESSION_ID`):

```bash
dll=$(scripts/build-headless-local.sh)
# from a login shell on the VT you want the compositor on (loginctl list-sessions):
systemctl --user reset-failed composit-local 2>/dev/null
systemd-run --user --unit composit-local \
  -p StandardOutput=file:/tmp/composit-local.log -p StandardError=file:/tmp/composit-local.log \
  --working-directory=$HOME/Dev/rbt-composit -E COMPOSIT_EXE="${dll%.dll}" \
  $HOME/Dev/rbt-composit/scripts/run-local.sh --theme wm2 --test-control-port 9100
systemd-run --user --unit composit-foot -E WAYLAND_DISPLAY=wayland-0 -E XDG_RUNTIME_DIR=/run/user/1000 foot
```

- Session discovery (`Logind.Session.tryOpen`): `XDG_SESSION_ID` → `GetSessionByPID` → the
  user's only seated session (or the one on the foreground VT). The middle step fails for
  anything started with `systemd-run --user`, since those units live in `user@.service`
  rather than `session-N.scope` — hence the scan. Pass `-E XDG_SESSION_ID=3` to systemd-run
  to be explicit when several of your sessions have a VT.
- No `sudo setfacl` and no `sudo chvt`: logind hands over the devices, and the session does
  not have to be the active one to take control (devices arrive paused and activate when the
  VT comes forward). `systemctl stop gdm` is no longer needed either — GNOME can keep tty2.
- **Ctrl+Alt+F1..F12 switches VT** (`Seat.SwitchTo`, handled in `dispatchKey`); switching back
  re-mode-sets and resumes input. Quit with the wm2 root menu's Exit or `systemctl --user stop
  composit-local`.
- Startup log says which mode is in effect: `[logind] session N on seat0 vtM ...` +
  `[init] logind handover armed`, or `[init] No logind session: opening /dev/dri and
  /dev/input directly ... Ctrl+Alt+Fn exits instead of switching VT`.
- `COMPOSIT_LOGIND_FORCE=1` passes `force=true` to TakeControl, **stealing** the session from
  whoever holds it (i.e. from mutter, if you run it inside the GNOME session). The other
  compositor loses its devices and usually its display — only for deliberate experiments.
- Fallback path (no logind: VM, container, an uncontrollable session) is unchanged: the
  compositor opens the device nodes itself, needs the ACLs `scripts/run-local.sh` tries to
  set, and Ctrl+Alt+Fn exits (dropping DRM master) as the escape hatch.
- `scripts/run-local.sh` also mutes the launching VT (KD_GRAPHICS + keyboard K_OFF via sudo)
  so keystrokes don't leak into the shell underneath, and restores it on exit (even on crash).
  Both sudo steps are best-effort now.
- Drive it remotely via the test-control port (line-JSON over TCP):
  `printf '{"cmd":"screenshot","args":{"path":"/tmp/s.png"}}\n' | ncat -w3 127.0.0.1 9100`
  (`mousedown`/`mouseup`/`keypress` go through the real input path; `click` only reaches
  Wayland clients, not builtin windows).

## AI Server Deployment

The AI server (`ssh ai`, user `will`) has different FFmpeg library versions than the build machine, so `libcomposit_ffmpeg.so` must be compiled on the target.

### Deploy

```bash
# Build
stage=$(scripts/build-headless-local.sh --stage-only)
dotnet publish "$stage/rbt-composit/Rbt.Composit.fsproj" -c Release -r linux-x64 --self-contained \
  --artifacts-path "$stage/artifacts" -o "$stage/publish"

# Sync (exclude the native helper - it must be built on target) and its C source
rsync -az --exclude '*.pdb' --exclude 'libcomposit_ffmpeg.so' "$stage/publish/" ai:~/composit/
rsync -az src/Streaming/ffmpeg_helpers.c ai:~/composit/src/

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

The service unit is at `~/.config/systemd/user/composit.service`. Update its `ExecStart` executable to `Rbt.Composit` in the same install directory (keep the existing arguments) and run `systemctl --user daemon-reload` before restarting. The service name and install path are unchanged.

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

- **Projects**: `Rbt.Composit.Core.fsproj` (compositor: Wayland, render, input, DRM/headless backends), `Rbt.Composit.Streaming.fsproj` (in-process remote desktop: encoders, WebSocket/WebRTC/UDP transports, audio, native helper `src/Streaming/ffmpeg_helpers.c` + CUDA kernel, `web/index.html`), `Rbt.Composit.fsproj` (entry exe; references both). The core talks to streaming only through `src/RemoteDesktop.fs` (`IStreamingSink`, `IFrameSource`, `RemoteInput`); `Main.fs` passes `Composit.StreamingHost.create` to `Program.run`. Streaming is on only with `--ws-port N` and/or `--stream-port N`; without them no encoder code runs and FFmpeg/CUDA/libopus are never loaded.
- **Encoder**: H.264, tried in order: NVENC GL-direct (zero-copy from the compositing FBO) → NVENC/CUDA → h264_vaapi (Intel iGPU, via `composit_vaapi_*` helpers in `src/Streaming/ffmpeg_helpers.c`) → libx264/FFmpeg CPU fallback. `COMPOSIT_ENCODER=nvenc|vaapi|cpu` forces one for testing. All output Annex B.
- **Display backends**: DRM/KMS with GLES-direct scanout (GBM surface + EGL context shared with the compositing GL backend; first frame mode-sets, then async page flips with completion events on the event loop), falling back to CPU dumb-buffer mode-setting if EGL fails, falling back to headless if no DRM master/connector. `--headless` forces headless.
- **DRM testing**: `Rbt.Composit --qemu-drm-test` boots an Alpine VM (virtio-gpu, kms_swrast GLES) and verifies real scanout via QMP screendumps in `qemu-work/screenshots/`. In the staged checkout, run `dotnet publish Rbt.Composit.fsproj -c Release -r linux-musl-x64 --self-contained --artifacts-path "$stage/artifacts" -o publish-musl -p:ErrorOnDuplicatePublishOutputFiles=false` first.
- **Streaming**: WebSocket server on port 9001, binary frames with 6-byte header (type, keyframe flag, timestamp) + NAL data
- **Web client**: Converts Annex B → AVCC format in JS, uses WebCodecs `avc1` decoder with AVCDecoderConfigurationRecord built from SPS/PPS
- **Wayland socket**: `/run/user/1002/wayland-0`, shared with containers via volume mount
