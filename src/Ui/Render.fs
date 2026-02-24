/// Render UI apps using renderer library
module Composit.Ui.Render

open Renderer
open Composit.Ui.Widget
open Composit.Ui.Layout
open Composit.Ui.Apps

/// Render an app window to a DrawContext, returning commands
let renderAppWindowToCmds (window: AppWindow) : Cmd list =
    let ctx = DrawContext()

    // Clear with surface color
    ctx.Clear(Colors.surface)

    // Build the widget tree
    let widget = window.Builder()

    // Layout within window bounds (excluding title bar which compositor draws)
    let bounds = {
        X = 0.0f
        Y = 0.0f
        Width = float32 window.Width
        Height = float32 window.Height
    }

    // Measure and layout
    let layoutNode = layout widget bounds

    // Paint
    paint ctx layoutNode

    ctx.ToCmds()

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
    let mutable tickCounter = 0

    /// Add a window
    member _.AddWindow(window: AppWindow) =
        windows <- window :: windows

    /// Get all windows
    member _.Windows = windows

    /// Tick all apps (call once per frame or periodically)
    member _.Tick() =
        tickCounter <- tickCounter + 1
        // Update clock every frame — marks its own window dirty
        Clock.tick()
        // Update desktop panel clock
        DesktopPanel.tickClock()
        // Update system monitor every 60 frames (~1 second at 60fps)
        if tickCounter % 60 = 0 then
            SystemMonitor.tick()
        // Clock and panel update every frame; other windows only redraw on interaction
        for w in windows do
            match w.Title with
            | "Clock" | "Panel" -> w.NeedsRedraw <- true
            | "System Monitor" -> if tickCounter % 60 = 0 then w.NeedsRedraw <- true
            | _ -> ()
