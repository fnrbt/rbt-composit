/// Cross-layer system status, rendered by the System Settings applet. Lives in
/// Core (plain types, no D-Bus); the Session layer populates it from
/// NetworkManager / UPower over D-Bus (same inbound pattern as Toasts).
module Composit.Applets.SystemState

type NetConn = { Name: string; Kind: string }

let mutable Hostname =
    try System.Net.Dns.GetHostName() with _ -> "localhost"

/// Friendly NetworkManager state text ("connected", "disconnected", …).
let mutable NetworkState = "unknown"
/// Primary connection type as reported by NM (e.g. "802-11-wireless").
let mutable PrimaryKind = ""
let mutable Connections: NetConn list = []
/// (percent, stateText) when a battery is present; None on AC-only machines.
let mutable Battery: (int * string) option = None
/// Current output resolution (width, height); set by the compositor.
let mutable Resolution: (int * int) = (1920, 1080)
/// Number of connected clients / mapped windows, for the About pane.
let mutable WindowCount = 0
/// How the compositor is presenting (e.g. "DRM", "Headless", "Streaming").
let mutable DisplayMode = "Headless"
