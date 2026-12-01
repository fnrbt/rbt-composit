/// Backend abstraction (mirrors wlr_backend)
/// Backends provide hardware access: displays, input, etc.
module Composit.Backend

open System
open Rbt.EventLoop.WlCore
open Rbt.EventLoop.EventLoop
open Composit.Output
open Rbt.Renderer

/// Fast path for an opaque, topmost client update. Every other scene change or
/// command whose coverage cannot be proven disjoint falls back to full raster.
module SceneDamage =
    let tryUpdate (target: Framebuffer) (commands: Cmd list) (source: Framebuffer) (rects: Composit.Compositor.DamageRect list) =
        let mutable found = false
        let mutable safe = true
        let mutable ox = 0
        let mutable oy = 0
        let mutable regions : (int * int * int * int) list = []
        let intersects x y w h =
            regions |> List.exists (fun (rx, ry, rw, rh) ->
                int64 x < int64 rx + int64 rw && int64 rx < int64 x + int64 w &&
                int64 y < int64 ry + int64 rh && int64 ry < int64 y + int64 h)
        let rec containsSource cmds =
            cmds |> List.exists (function
                | Blit(fb, _, _) -> obj.ReferenceEquals(fb, source)
                | Group(_, _, children) | Clip(_, _, children) | Filtered(_, children)
                | SaveRestore children | Blend(_, children) | AntiAlias(_, children)
                | BackdropFilter(_, _, _, children) | Group3D(_, _, children) -> containsSource children
                | Mask(mask, children) -> containsSource mask || containsSource children
                | _ -> false)
        let rec visit tx ty cmds =
            for cmd in cmds do
                match cmd with
                | Group(m, opacity, children) when opacity = 1.0 && m.M11 = 1.0 && m.M22 = 1.0 && m.M12 = 0.0 && m.M21 = 0.0 && m.DX = floor m.DX && m.DY = floor m.DY ->
                    visit (tx + int m.DX) (ty + int m.DY) children
                | SaveRestore children -> visit tx ty children
                | Blit(fb, pos, opacity) when obj.ReferenceEquals(fb, source) ->
                    if found || opacity <> 1.0 || float pos.X <> floor (float pos.X) || float pos.Y <> floor (float pos.Y) then safe <- false
                    else
                        found <- true
                        ox <- tx + int (float pos.X)
                        oy <- ty + int (float pos.Y)
                        regions <-
                            rects |> List.choose (Composit.Compositor.BufferDamage.clip source.W source.H)
                            |> List.choose (fun (x, y, w, h) ->
                                let screenRect : Composit.Compositor.DamageRect = { X = ox + x; Y = oy + y; Width = w; Height = h }
                                Composit.Compositor.BufferDamage.clip target.W target.H screenRect)
                | Blit(fb, pos, _) when found ->
                    // Fractional positions truncate after transformation; pad the
                    // bounds so either rounding direction remains conservative.
                    let x = tx + int (floor (float pos.X)) - 1
                    let y = ty + int (floor (float pos.Y)) - 1
                    if intersects x y (fb.W + 2) (fb.H + 2) then safe <- false
                | FillPath(path, _, _) when found ->
                    let mutable minX = Double.PositiveInfinity
                    let mutable minY = Double.PositiveInfinity
                    let mutable maxX = Double.NegativeInfinity
                    let mutable maxY = Double.NegativeInfinity
                    let mutable linear = true
                    for seg in path do
                        match seg with
                        | MoveTo p | LineTo p ->
                            minX <- min minX (float p.X); minY <- min minY (float p.Y)
                            maxX <- max maxX (float p.X); maxY <- max maxY (float p.Y)
                        | Close -> ()
                        | _ -> linear <- false
                    if not linear then safe <- false
                    elif minX <> Double.PositiveInfinity then
                        let x, y = tx + int (floor minX) - 1, ty + int (floor minY) - 1
                        let w, h = int (ceil maxX - floor minX) + 2, int (ceil maxY - floor minY) + 2
                        if intersects x y w h then safe <- false
                | (Group(_, _, children) | Clip(_, _, children) | Filtered(_, children)
                  | Blend(_, children) | AntiAlias(_, children) | BackdropFilter(_, _, _, children)
                  | Group3D(_, _, children)) when not found ->
                    if containsSource children then safe <- false
                | Mask(mask, children) when not found ->
                    if containsSource mask || containsSource children then safe <- false
                | _ when found -> safe <- false
                | _ -> ()
        visit 0 0 commands
        if not found || not safe || regions.IsEmpty then false
        else
            let src = source.Px.Span
            let mutable opaque = true
            for (x, y, w, h) in regions do
                for row in y .. y + h - 1 do
                    for col in x .. x + w - 1 do
                        if Pixel.a src.[(row - oy) * source.W + col - ox] <> 255uy then opaque <- false
            if not opaque then false
            else
                let dst = target.Px.Span
                for (x, y, w, h) in regions do
                    for row in y .. y + h - 1 do
                        src.Slice((row - oy) * source.W + x - ox, w).CopyTo(dst.Slice(row * target.W + x, w))
                true

/// Backend capabilities
type BackendFeatures = {
    Timeline: bool
}

/// Backend events
type BackendEvents = {
    NewOutput: WlSignal<WlrOutput>
    NewInput: WlSignal<obj>
    Destroy: WlSignal<unit>
}

/// Backend interface
type IBackend =
    abstract member Start: unit -> bool
    abstract member Destroy: unit -> unit
    abstract member Events: BackendEvents
    abstract member Features: BackendFeatures
    abstract member BufferCaps: BufferCaps
    abstract member DrmFd: int

/// Headless backend - no real hardware, for testing/nested
type HeadlessBackend(loop: IoUringEventLoop) =
    let outputs = WlList<WlrOutput>()
    let mutable started = false
    let mutable outputCounter = 0

    let events : BackendEvents = {
        NewOutput = new WlSignal<WlrOutput>()
        NewInput = new WlSignal<obj>()
        Destroy = new WlSignal<unit>()
    }

    let features = { Timeline = true }

    /// Create a virtual output
    member this.AddOutput(width: int, height: int) =
        outputCounter <- outputCounter + 1
        let name = sprintf "HEADLESS-%d" outputCounter
        let output = new WlrOutput(name, loop)

        // Add a mode
        output.AddMode({
            Width = width
            Height = height
            RefreshMhz = 60000
            Preferred = true
        })

        outputs.Append(output)

        if started then
            events.NewOutput.Emit(output)

        output

    interface IBackend with
        member _.Start() =
            printfn "[headless] Starting backend"
            started <- true
            outputs.ForEach(fun output -> events.NewOutput.Emit(output))
            true

        member _.Destroy() =
            printfn "[headless] Destroying backend"
            outputs.ForEach(fun output -> output.Destroy())
            outputs.Clear()
            events.Destroy.Emit(())

        member _.Events = events
        member _.Features = features
        member _.BufferCaps = BufferCaps.DataPtr ||| BufferCaps.Shm
        member _.DrmFd = -1

/// Create headless backend
let createHeadless (loop: IoUringEventLoop) =
    HeadlessBackend(loop)

/// Auto-create backend based on environment
/// Real implementation would check WAYLAND_DISPLAY, DISPLAY, /dev/dri, etc.
let autocreate (loop: IoUringEventLoop) : IBackend =
    printfn "[backend] Auto-detecting backend..."

    // For now, always headless
    // TODO: Check for:
    // - WAYLAND_DISPLAY -> Wayland nested backend
    // - DISPLAY -> X11 backend
    // - /dev/dri/* -> DRM/KMS backend
    let backend = createHeadless loop
    backend :> IBackend
