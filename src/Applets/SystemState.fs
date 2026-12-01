/// Cross-layer system status, rendered by the System Settings applet. Lives in
/// Core (plain types, no D-Bus); the Session layer populates it from
/// NetworkManager / UPower over D-Bus (same inbound pattern as Toasts).
module Composit.Applets.SystemState

open Wisp.Reactive

type NetConn = { Name: string; Kind: string }

let Hostname =
    try System.Net.Dns.GetHostName() with _ -> "localhost"

/// Friendly NetworkManager state text ("connected", "disconnected", …).
let NetworkState = signal "unknown"
/// Primary connection type as reported by NM (e.g. "802-11-wireless").
let PrimaryKind = signal ""
let Connections = signal ([]: NetConn list)
/// (percent, stateText) when a battery is present; None on AC-only machines.
let Battery = signal (None: (int * string) option)
/// Current output resolution (width, height); set by the compositor.
let Resolution = signal (1920, 1080)
/// Number of connected clients / mapped windows, for the About pane.
let WindowCount = signal 0
/// How the compositor is presenting (e.g. "DRM", "Headless", "Streaming").
let DisplayMode = signal "Headless"
