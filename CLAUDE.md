# Composit - F# Wayland Compositor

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

- **Encoder**: H.264 via h264_nvenc (NVENC hardware) or libx264 (software fallback), High profile, Annex B format
- **Streaming**: WebSocket server on port 9001, binary frames with 6-byte header (type, keyframe flag, timestamp) + NAL data
- **Web client**: Converts Annex B → AVCC format in JS, uses WebCodecs `avc1` decoder with AVCDecoderConfigurationRecord built from SPS/PPS
- **Wayland socket**: `/run/user/1002/wayland-0`, shared with containers via volume mount
