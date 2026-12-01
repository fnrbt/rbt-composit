/// Render UI apps using renderer library
module Composit.Shell.Render

open Rbt.Renderer
open Composit.Shell.Apps

let private sharedRaster = Raster.create()

let layoutRoot (root: Wisp.Layout.Element) width height =
    root.Layout(Wisp.Layout.BoxConstraints.tightWH (float width) (float height))
    Wisp.Layout.flushLayout ()

let renderRoot (root: Wisp.Layout.Element) width height background =
    layoutRoot root width height
    sharedRaster.Init width height
    sharedRaster.Submit (Clear background :: root.Paint(0.0, 0.0))
    sharedRaster.Finish()

/// Cache by window identity, not title: titles need not be unique or immutable.
let private fbCache = System.Collections.Generic.Dictionary<AppWindow, Framebuffer>(HashIdentity.Reference)

let renderAppWindowToFramebuffer (window: AppWindow) : Framebuffer =
    match fbCache.TryGetValue window with
    | true, fb when not window.NeedsRedraw && fb.W = window.Width && fb.H = window.Height -> fb
    | cached, fb ->
        layoutRoot window.Root window.Width window.Height
        if cached && fb.W = window.Width && fb.H = window.Height then
            sharedRaster.InitInto fb
        else
            sharedRaster.Init window.Width window.Height
        let bg = (Theme.currentUiTheme()).SurfaceColor
        sharedRaster.Submit (Clear bg :: window.Root.Paint(0.0, 0.0))
        let result = sharedRaster.Finish()
        fbCache.[window] <- result
        window.NeedsRedraw <- false
        result


/// Drop invalidation callbacks and queued layout boundaries before disposing an owner.
let detachRoot (root: Wisp.Layout.Element) =
    root.OnInvalidate <- None
    let rec belongsToRoot (element: Wisp.Layout.Element) =
        if obj.ReferenceEquals(element, root) then true
        else
            match element.Parent with
            | Some parent -> belongsToRoot parent
            | None -> false
    Wisp.Layout.Scheduler.Dirty.RemoveWhere(fun element -> belongsToRoot element) |> ignore

let disposeWindows (windows: AppWindow list) =
    for window in windows do
        detachRoot window.Root
        window.Dispose()
    fbCache.Clear()

/// State for managing built-in app windows
type AppWindowManager() =
    let mutable windows: AppWindow list = []

    /// Add a window
    member _.AddWindow(window: AppWindow) =
        window.Root.OnInvalidate <- Some (fun () -> window.NeedsRedraw <- true)
        windows <- window :: windows

    /// Get all windows
    member _.Windows = windows

    /// Update time-driven data; retained bindings invalidate their owning window.
    member _.Tick() : bool =
        Clock.tick()
        SystemMonitor.tick()
        DesktopPanel.tickClock() |> ignore
        windows |> List.exists (fun w -> w.Visible && w.NeedsRedraw)
