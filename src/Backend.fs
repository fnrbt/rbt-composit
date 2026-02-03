/// Backend abstraction (mirrors wlr_backend)
/// Backends provide hardware access: displays, input, etc.
module Composit.Backend

open System
open Composit.WlCore
open Composit.EventLoop
open Composit.Output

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
