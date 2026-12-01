/// Output abstraction (mirrors wlr_output)
/// Represents a display/monitor
module Composit.Output

open System
open System.Buffers
open Rbt.EventLoop.WlCore
open Rbt.EventLoop.EventLoop

/// Output mode (resolution + refresh rate)
[<Struct>]
type OutputMode = {
    Width: int
    Height: int
    RefreshMhz: int  // Refresh rate in millihertz (60000 = 60Hz)
    Preferred: bool
}

/// Output state for atomic commits
type OutputState = {
    mutable Enabled: bool
    mutable Mode: OutputMode option
    mutable CustomMode: OutputMode option
    mutable Scale: float32
    mutable Transform: int  // WL_OUTPUT_TRANSFORM_*
    mutable AdaptiveSyncEnabled: bool
}

module OutputState =
    let create () = {
        Enabled = false
        Mode = None
        CustomMode = None
        Scale = 1.0f
        Transform = 0
        AdaptiveSyncEnabled = false
    }

/// Output events
type OutputEvents = {
    Frame: WlSignal<unit>
    Damage: WlSignal<WlrBox>
    NeedsFrame: WlSignal<unit>
    PrecommitState: WlSignal<OutputState>
    Commit: WlSignal<OutputState>
    Present: WlSignal<unit>
    Bind: WlSignal<unit>
    Description: WlSignal<unit>
    RequestState: WlSignal<OutputState>
    Destroy: WlSignal<unit>
}

/// Framebuffer for software rendering
type Framebuffer = {
    Width: int
    Height: int
    Stride: int
    Format: uint32  // DRM fourcc
    Data: Memory<byte>
    Owner: IMemoryOwner<byte>
}

module Framebuffer =
    let DRM_FORMAT_XRGB8888 = 0x34325258u
    let DRM_FORMAT_ARGB8888 = 0x34325241u

    let create width height =
        let stride = width * 4
        let size = stride * height
        let owner = MemoryPool<byte>.Shared.Rent(size)
        {
            Width = width
            Height = height
            Stride = stride
            Format = DRM_FORMAT_XRGB8888
            Data = owner.Memory.Slice(0, size)
            Owner = owner
        }

    let dispose (fb: Framebuffer) =
        fb.Owner.Dispose()

    /// Fill with solid color (XRGB)
    let clear (fb: Framebuffer) (r: byte) (g: byte) (b: byte) =
        let span = fb.Data.Span
        let pixel = uint32 b ||| (uint32 g <<< 8) ||| (uint32 r <<< 16) ||| 0xFF000000u
        let pixelBytes = BitConverter.GetBytes(pixel)
        for y in 0 .. fb.Height - 1 do
            let rowStart = y * fb.Stride
            for x in 0 .. fb.Width - 1 do
                let offset = rowStart + x * 4
                span.[offset] <- pixelBytes.[0]
                span.[offset + 1] <- pixelBytes.[1]
                span.[offset + 2] <- pixelBytes.[2]
                span.[offset + 3] <- pixelBytes.[3]

/// Output implementation
type WlrOutput(name: string, loop: IoUringEventLoop) =
    let modes = ResizeArray<OutputMode>()
    let state = OutputState.create()
    let mutable currentMode: OutputMode option = None
    let mutable framebuffer: Framebuffer option = None
    let mutable frameCount = 0UL
    let mutable timerSource: EventSource option = None

    let events = {
        Frame = WlSignal<unit>()
        Damage = WlSignal<WlrBox>()
        NeedsFrame = WlSignal<unit>()
        PrecommitState = WlSignal<OutputState>()
        Commit = WlSignal<OutputState>()
        Present = WlSignal<unit>()
        Bind = WlSignal<unit>()
        Description = WlSignal<unit>()
        RequestState = WlSignal<OutputState>()
        Destroy = WlSignal<unit>()
    }

    /// Add a supported mode
    member _.AddMode(mode: OutputMode) =
        modes.Add(mode)
        if mode.Preferred && currentMode.IsNone then
            currentMode <- Some mode

    /// Get all modes
    member _.Modes = modes :> seq<OutputMode>

    /// Get preferred mode
    member _.PreferredMode =
        modes |> Seq.tryFind (fun m -> m.Preferred)
        |> Option.orElse (modes |> Seq.tryHead)

    /// Output name (e.g., "HDMI-A-1")
    member _.Name = name

    /// Current dimensions
    member _.Width = currentMode |> Option.map (fun m -> m.Width) |> Option.defaultValue 0
    member _.Height = currentMode |> Option.map (fun m -> m.Height) |> Option.defaultValue 0
    member _.RefreshMhz = currentMode |> Option.map (fun m -> m.RefreshMhz) |> Option.defaultValue 0

    /// Events
    member _.Events = events

    /// State
    member _.State = state

    /// Current framebuffer
    member _.Framebuffer = framebuffer

    /// Frame counter
    member _.FrameCount = frameCount

    /// Enable output and start frame timer
    member this.Enable(enabled: bool) =
        state.Enabled <- enabled
        if enabled then
            // Create framebuffer if needed
            match currentMode with
            | Some mode when framebuffer.IsNone ->
                framebuffer <- Some (Framebuffer.create mode.Width mode.Height)
            | _ -> ()

            // Start frame timer (~60 FPS)
            let callback () =
                if state.Enabled then
                    frameCount <- frameCount + 1UL
                    events.Frame.Emit(())
                    true
                else
                    false
            timerSource <- Some (loop.AddTimer(16, callback))
        else
            match timerSource with
            | Some src -> loop.RemoveSource(src)
            | None -> ()
            timerSource <- None

    /// Set mode
    member _.SetMode(mode: OutputMode) =
        currentMode <- Some mode
        state.Mode <- Some mode

        // Recreate framebuffer
        framebuffer |> Option.iter Framebuffer.dispose
        framebuffer <- Some (Framebuffer.create mode.Width mode.Height)

    /// Commit current state (atomic modesetting pattern)
    member _.Commit() =
        events.PrecommitState.Emit(state)
        events.Commit.Emit(state)
        events.Present.Emit(())
        true

    /// Destroy output
    member this.Destroy() =
        this.Enable(false)
        framebuffer |> Option.iter Framebuffer.dispose
        framebuffer <- None
        events.Destroy.Emit(())

    interface IDisposable with
        member this.Dispose() = this.Destroy()

/// Output layout for multi-monitor setups (mirrors wlr_output_layout)
type OutputLayout() =
    let outputs = ResizeArray<WlrOutput * int * int>()  // output, x, y
    let changeSignal = WlSignal<unit>()
    let destroySignal = WlSignal<unit>()

    /// Add output at position
    member _.Add(output: WlrOutput, x: int, y: int) =
        outputs.Add((output, x, y))
        changeSignal.Emit(())

    /// Add output, auto-positioning after existing outputs
    member this.AddAuto(output: WlrOutput) =
        let x = outputs |> Seq.sumBy (fun (o, ox, _) -> o.Width)
        this.Add(output, x, 0)

    /// Remove output
    member _.Remove(output: WlrOutput) =
        let idx = outputs |> Seq.tryFindIndex (fun (o, _, _) -> obj.ReferenceEquals(o, output))
        idx |> Option.iter (fun i -> outputs.RemoveAt(i))
        changeSignal.Emit(())

    /// Get all outputs with positions
    member _.Outputs = outputs |> Seq.map (fun (o, x, y) -> o, x, y)

    /// Get output at coordinate
    member _.OutputAt(x: float, y: float) =
        outputs |> Seq.tryFind (fun (o, ox, oy) ->
            let xi, yi = int x, int y
            xi >= ox && xi < ox + o.Width &&
            yi >= oy && yi < oy + o.Height)
        |> Option.map (fun (o, _, _) -> o)

    /// Total bounding box
    member _.BoundingBox =
        if outputs.Count = 0 then
            WlrBox.empty
        else
            let minX = outputs |> Seq.map (fun (_, x, _) -> x) |> Seq.min
            let minY = outputs |> Seq.map (fun (_, _, y) -> y) |> Seq.min
            let maxX = outputs |> Seq.map (fun (o, x, _) -> x + o.Width) |> Seq.max
            let maxY = outputs |> Seq.map (fun (o, _, y) -> y + o.Height) |> Seq.max
            { X = minX; Y = minY; Width = maxX - minX; Height = maxY - minY }

    member _.ChangeSignal = changeSignal
    member _.DestroySignal = destroySignal

    member _.Destroy() =
        destroySignal.Emit(())
        outputs.Clear()
