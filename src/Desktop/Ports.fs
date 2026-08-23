/// DesktopPorts — the single seam between the compositor and its surrounding
/// desktop session. The compositor *core* calls these outbound; the Session
/// layer supplies the implementations (app launcher, logind, notifications,
/// portal). Intentionally expressed in primitive types so this file can sit at
/// the very bottom of the dependency stack with no compositor coupling, which
/// keeps the future Composit.Core free of any D-Bus reference.
///
/// This replaces scattered module-level mutable callbacks (e.g. the launcher
/// baked into Program.fs) with one explicit record. Defaults are self-contained
/// so the compositor still runs standalone with no session wired up.
module Composit.Desktop.Ports

/// Outbound dependencies of the compositor on its session/environment.
type DesktopPorts =
    { /// Launch a client application by command line.
      SpawnClient: string -> unit
      // --- outbound events (no-ops until the Session layer wires them) ---
      /// A toplevel became mapped (id, title) — for taskbars / status.
      ToplevelMapped: int -> string -> unit
      /// A toplevel was unmapped/destroyed (id).
      ToplevelClosed: int -> unit
      /// The clipboard selection changed (offered MIME types).
      SelectionChanged: string list -> unit
      /// Idle state crossed a threshold (true = idle) — logind idle hint / screensaver.
      IdleStateChanged: bool -> unit
      /// A client requested the session be locked (ext-session-lock).
      SessionLockRequested: unit -> unit
      /// A media key was pressed: "playpause" | "next" | "previous" | "stop"
      /// (routed to MPRIS players by the session).
      MediaKey: string -> unit }

/// Native launcher: run the command as a direct child via `sh -c`. Children
/// inherit WAYLAND_DISPLAY/XDG_RUNTIME_DIR from us, so they connect back. This
/// is what a real seat (DRM laptop, demo VM) wants; the AI server wants docker.
let nativeSpawnLauncher (cmd: string) =
    try
        let psi = System.Diagnostics.ProcessStartInfo("/bin/sh")
        psi.ArgumentList.Add("-c")
        psi.ArgumentList.Add(cmd)
        psi.UseShellExecute <- false
        System.Diagnostics.Process.Start psi |> ignore
    with ex -> printfn "[launch] native spawn of '%s' failed: %s" cmd ex.Message

/// The default launcher: docker exec into the apps container. This is the
/// behavior previously hardcoded as `launchAppCommand` in Program.fs.
let private dockerExecLauncher (cmd: string) =
    try
        let psi = System.Diagnostics.ProcessStartInfo("docker")
        psi.ArgumentList.Add("exec")
        psi.ArgumentList.Add("-d")
        psi.ArgumentList.Add("wayland-client-apps-1")
        psi.ArgumentList.Add(cmd)
        psi.UseShellExecute <- false
        System.Diagnostics.Process.Start(psi) |> ignore
    with ex ->
        printfn "[launch] Failed to launch %s through docker: %s" cmd ex.Message

/// Standalone defaults: the launcher works; session events are no-ops.
let defaults: DesktopPorts =
    { SpawnClient = dockerExecLauncher
      ToplevelMapped = fun _ _ -> ()
      ToplevelClosed = fun _ -> ()
      SelectionChanged = fun _ -> ()
      IdleStateChanged = fun _ -> ()
      SessionLockRequested = fun () -> ()
      MediaKey = fun _ -> () }

/// The active ports. The Session entry point overrides this at startup; until
/// then (and in standalone/headless runs) the defaults apply.
let mutable current: DesktopPorts = defaults

/// Inbound capability (Session → Core): capture the current frame to `path`
/// (PNG), returning success. Program.fs sets this; the portal Screenshot backend
/// calls it. Default fails until wired.
let mutable captureScreenshot: string -> bool = fun _ -> false

/// Inbound (Session → Core): show the file-chooser dialog. Args: title, saveMode,
/// suggestedName, and a continuation given the chosen file:// URIs (None = cancel).
/// The portal FileChooser backend calls this; default cancels immediately.
let mutable requestFileChooser: string -> bool -> string -> (string list option -> unit) -> unit =
    fun _ _ _ cont -> cont None

/// Inbound (Session → Core): set the desktop wallpaper from a local image path.
/// Returns true if applied. The Wallpaper portal backend calls this; default is
/// a no-op until the renderer/background wires it.
let mutable setWallpaper: string -> bool = fun _ -> false

/// Inbound (Session → Core): the active power profile changed (power-saver /
/// balanced / performance) — for the System Settings pane. No-op until wired.
let mutable onPowerProfile: string -> unit = fun _ -> ()
