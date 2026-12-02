# CompositRemote Android viewer

Android port of the macOS viewer. Same wire protocol (direct UDP H.264 from
`src/Streaming/Streaming.fs`); MediaCodec replaces VideoToolbox and a `SurfaceView`
replaces the Metal view.

## Build

There's no checked-in Gradle wrapper (we don't have an Android dev environment
on the Linux VM that authored this). On a machine with the Android SDK + a
recent Gradle (>= 8.7):

```sh
cd android-viewer
gradle wrapper
./gradlew assembleDebug
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

Or just open the folder in Android Studio (Iguana / Jellyfish or newer) and let
it generate the wrapper. Min SDK is 24, target/compile SDK is 34.

## Connect

Launch the app, enter the compositor host (your AI server / dev box reachable
over the VPN) and the UDP port the streamer is listening on, tap **Connect**.

The toolbar shows the current connection state, and a top-right HUD over the
video shows decoded FPS / packet / frame counts.

## Input

### Pointer / scroll / zoom (touch & mouse)

- 1 finger tap or drag → absolute mouse-move + button 1 (down on touch,
  up on lift). At >1x zoom, the same gesture but the remote pointer moves
  in remote-space (so a 100px finger drag at 2x is 50 remote-px).
- 2 fingers pinching → zoom around the pinch focus (1x..8x). Use the **1x**
  toolbar button to reset.
- 2 fingers dragging (no pinch):
  - At zoom == 1.0 → scroll wheel (bucketed at ~16 px per click).
  - At zoom  > 1.0 → pan the zoomed video.
- Connected USB / Bluetooth mouse → `BUTTON_PRIMARY`/`SECONDARY`/`TERTIARY`
  map to evdev buttons 1/3/2; scroll wheel → server scroll events.

### Keys

- Hardware keyboard → KeyEvents are mapped to Linux `KEY_*` scancodes by
  `InputMapper.kt` (letters, digits, F-row, modifiers, arrows/nav, numpad).
- **Keyboard** toolbar button shows the soft IME. Text commits are translated
  to scancodes via `CharToKey.kt`, including the right shift bracketing for
  uppercase letters and shifted symbols (`!@#$%^&*() _+{}|:"~<>?`).
- Extras bar (always pinned above the IME, à la Termux / AVNC), two rows
  always visible:
  - Top row: `F1..F12 Ins Del PgUp PgDn` (horizontally scrollable).
  - Bottom row: `Esc Tab \` | Ctrl Alt Shift Super ← ↑ ↓ → Home End`.
  - **Three-state modifiers** (Ctrl / Alt / Shift / Super):
    - Tap to **arm** (amber) — modifier is held only for the very next
      keystroke or mouse click, then auto-releases. E.g. tap Ctrl, tap `c`
      on the soft keyboard → remote sees Ctrl+C, Ctrl already released.
    - Long-press to **lock** (blue) — modifier stays held until tapped again.
      Use for chords like Ctrl+drag, or for typing several keys with the same
      modifier (open menu, navigate with arrows, pick item).
    - Tap a locked or armed modifier to release it.
  - The IME's automatic Shift bracketing for uppercase / shifted symbols
    notices when you've already armed or locked Shift and skips its own
    bracketing — locked Shift survives typing a single character.

## Protocol notes (mirrors the Mac viewer)

- Video datagram: 16-byte LE header (`seq u32 | ts u32 | fragIdx u16 |
  fragCount u16 | frameType u8 | flags u8 | payloadLen u16`) + Annex-B payload.
- Input datagrams: `0x01` mouse-move (i16 x, i16 y), `0x02` mouse-button
  (u8 button, u8 pressed), `0x03`/`0x04` key-down/up (u32 scancode), `0x05`
  scroll (i16 dx, i16 dy).
- Control: `0x10` client hello (sent every 750 ms as keepalive), `0x11`
  keyframe request.

The app sends a periodic `0x10` + mouse-move keepalive so the UDP server
registers the client endpoint, plus an initial `0x11` keyframe request on
every (re)connect or surface bind.

## Known limitations

- MediaCodec rendering bypasses CPU pixel buffers; if you wanted to add a CPU
  filter (CoreImage-equivalent), feed `MediaCodec` an `ImageReader` instead of
  the TextureView's surface.
- No SPS parsing — `H264VideoDecoder` falls back to `1920x1080` initial
  allocation and re-sizes on `INFO_OUTPUT_FORMAT_CHANGED`. That's fine for the
  current compositor which never changes resolution mid-stream.
- Cleartext UDP is allowed because the compositor's direct stream isn't
  encrypted (the Mac viewer makes the same assumption); see
  `res/xml/network_security_config.xml`.
- TextureView (not SurfaceView) is used so we can `setTransform(Matrix)` for
  zoom + pan. The cost is the texture is composed through the View hierarchy
  rather than directly by SurfaceFlinger — at 1080p on phone hardware this is
  imperceptible, but on a Chromebook with a giant display you may want to
  swap back to SurfaceView and pipe pan/zoom through View.scaleX/translationX
  instead.
