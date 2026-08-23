/// Render UI apps using renderer library
module Composit.Shell.Render

open Renderer
open Composit.Shell.Apps

/// Render an app window to a DrawContext, returning commands
let renderAppWindowToCmds (window: AppWindow) : Cmd list =
    let widget = window.Builder()
    Clear (Theme.currentUiTheme()).SurfaceColor
    :: Composit.Ui.Render.buildCmds widget (float window.Width) (float window.Height)

/// Shared raster backend for built-in window rendering (avoids per-frame allocation)
let private sharedRaster = Raster.create()

/// Cached framebuffers keyed by window title
let private fbCache = System.Collections.Generic.Dictionary<string, Framebuffer>()

/// Render an app window to a Framebuffer, using cache when clean
let renderAppWindowToFramebuffer (window: AppWindow) : Framebuffer =
    if not window.NeedsRedraw then
        match fbCache.TryGetValue(window.Title) with
        | true, fb -> fb
        | _ ->
            // First render — allocate framebuffer
            let cmds = renderAppWindowToCmds window
            sharedRaster.Init window.Width window.Height
            sharedRaster.Submit cmds
            let fb = sharedRaster.Finish()
            fbCache.[window.Title] <- fb
            fb
    else
        let cmds = renderAppWindowToCmds window
        match fbCache.TryGetValue(window.Title) with
        | true, fb when fb.W = window.Width && fb.H = window.Height ->
            // Reuse cached framebuffer — zero allocation
            sharedRaster.InitInto fb
            sharedRaster.Submit cmds
            sharedRaster.Finish() |> ignore
            window.NeedsRedraw <- false
            fb
        | _ ->
            // Size changed or first render — allocate new
            sharedRaster.Init window.Width window.Height
            sharedRaster.Submit cmds
            let fb = sharedRaster.Finish()
            fbCache.[window.Title] <- fb
            window.NeedsRedraw <- false
            fb

/// State for managing built-in app windows
type AppWindowManager() =
    let mutable windows: AppWindow list = []

    /// Add a window
    member _.AddWindow(window: AppWindow) =
        windows <- window :: windows

    /// Get all windows
    member _.Windows = windows

    /// Tick the time-driven built-in apps. Driven by a 1 Hz event-loop timer (not
    /// once per composite), and only the windows whose *displayed* text actually
    /// moved are marked dirty — the panel clock is HH:mm, so it changes once a
    /// minute, while the clock face (HH:mm:ss) and the system monitor change every
    /// second. Returns true when something needs repainting.
    member _.Tick() : bool =
        Clock.tick()
        SystemMonitor.tick()
        let panelBefore = DesktopPanel.panelState.ClockText.Value
        DesktopPanel.tickClock()
        let panelChanged = DesktopPanel.panelState.ClockText.Value <> panelBefore
        let mutable dirty = false
        for w in windows do
            let needs =
                match w.Title with
                | "Clock" | "System Monitor" -> w.Visible
                | "Panel" -> w.Visible && panelChanged
                | _ -> false
            if needs then
                w.NeedsRedraw <- true
                dirty <- true
        dirty
