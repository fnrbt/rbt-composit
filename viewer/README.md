# @composit/desktop-viewer

Framework-agnostic, embeddable viewer for the [Composit](../) remote desktop.
One small package that any project can drop in to view + drive a Composit session
in the browser.

- **Transports:** WHEP (WebRTC) primary — video + optional **Opus audio** over RTP,
  input/cursor/clipboard over an unreliable DataChannel — with a **WebSocket +
  WebCodecs** fallback for environments where WebRTC/UDP is blocked.
- **Video:** hardware `VideoDecoder` (WebCodecs) on the WS path; the `<video>`
  element on the WHEP path; bitmap fallback if decoding fails.
- **Input:** mouse, keyboard (evdev scancodes), scroll, modifier sync, focus.
- **Clipboard:** two-way sync (desktop→browser writes `navigator.clipboard`;
  browser→desktop on paste).
- **Audio:** desktop audio streamed as an Opus track; unmuted on first user gesture.

## Usage

```ts
import { DesktopViewer } from '@composit/desktop-viewer';

const viewer = new DesktopViewer({
  canvas: document.querySelector('canvas')!,
  container: document.getElementById('screen')!, // input/focus target
  wrap: document.getElementById('wrap')!,        // optional, aspect-fit sizing
  ticket: () => api.getCompositTicket(),         // returns a single-use ticket
  whepUrl: '/desktop/whep',
  wsUrl: '/desktop/ws',                          // optional fallback
  audio: true,
  onStatus: (s) => setStatus(s),
  onStats: (s) => setStats(s),
  onNeedToken: (need) => setNeedToken(need),
  onClipboard: (text) => {/* already written to navigator.clipboard */},
});
viewer.start();
// later
viewer.destroy();
```

It manages its own listeners, reconnect, stats, and decoder recovery. The host
just supplies a `ticket()` and renders the status/overlay around the canvas.

## Build

```bash
npm install      # also runs the build via `prepare`
npm run build    # tsup → dist/{index.js (ESM), index.cjs, index.global.js (IIFE), index.d.ts}
```

Consume from another repo via a file dependency, e.g. in `package.json`:
`"@composit/desktop-viewer": "file:../rbt-composit/viewer"`.
