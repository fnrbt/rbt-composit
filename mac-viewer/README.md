# CompositRemote macOS viewer

Native macOS viewer for Composit's direct UDP H.264 stream.

Open `CompositRemote.xcodeproj` on macOS, build the `CompositRemote` target, and connect to the compositor host/port over the VPN.

The client expects the direct UDP protocol from `src/Streaming/Streaming.fs`:

- video datagrams: 16-byte little-endian fragment header plus H.264 Annex-B payload
- input datagrams: compact binary mouse/key/scroll messages

Current first milestone:

- UDP receive and fragment reassembly
- H.264 Annex-B parsing and VideoToolbox decode
- Metal/CoreImage display
- mouse, scroll, and physical-key scancode input

Notes:

- The app sends a keepalive mouse position so the UDP server registers the client endpoint.
- The app sends tentative `0x10` hello and `0x11` keyframe request packets. They are harmless if ignored by the server.
- If the compositor main loop is only starting the WebSocket streamer, wire `StreamingServer` back into `--stream-port` before testing this client.

