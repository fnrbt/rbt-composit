/// RemoteDesktop — the seam between the compositor core and remote-desktop
/// streaming (encoders, WebSocket/WebRTC/UDP transports, audio). Streaming runs
/// in-process so it can read the compositing FBO directly (zero-copy NVENC) and
/// inject input through the compositor's real input path, but it lives in its
/// own assembly (Rbt.Composit.Streaming). The core only sees these types, so it
/// never references encoder/FFmpeg/CUDA/WebRTC code, and the native libraries
/// those need are only loaded once a sink is created.
module Composit.RemoteDesktop

open System

/// Input and control messages from remote viewers. The core feeds them through
/// its own input handling (focus, grabs, wm, lock screen), exactly as local
/// devices; the streaming side only parses the wire formats.
type RemoteInput =
    | MouseMove of x: int * y: int
    /// Wire button code: 1 = left, 2 = right, 3 = middle (evdev = 0x10F + button).
    | MouseButton of button: int * pressed: bool
    | KeyDown of scancode: uint32
    | KeyUp of scancode: uint32
    | Scroll of dx: int * dy: int
    | SetClipboard of text: string
    /// Dynamic resolution: the viewer's viewport asks for this output size.
    | SetResolution of width: int * height: int
    | FileBegin of id: uint32 * name: string * size: int
    | FileChunk of id: uint32 * data: byte[]
    | FileEnd of id: uint32

/// What changed in the composited frame since the previous FrameReady.
type FrameDamage =
    /// Nothing was composited; the frame is offered again for viewer cadence
    /// (timestamps / keyframes on a static desktop).
    | Unchanged
    /// The whole output may have changed.
    | Full

/// Cursor presentation for viewers that draw the cursor client-side.
type RemoteCursor =
    /// Builtin cursor shape id (0 = hidden, 1 = default arrow, ...).
    | CursorShape of shape: byte
    | CursorImage of width: int * height: int * hotX: int * hotY: int * rgba: byte[]

/// Access to the compositor's output for encoders. Owned by the core; valid for
/// the lifetime of the sink.
type IFrameSource =
    /// Current output size in pixels.
    abstract Width: int
    abstract Height: int
    /// Number of frames composited so far.
    abstract FrameCount: uint64
    /// Blit the compositing FBO into a top-down GL_TEXTURE_2D (RGBA8) and return
    /// its name, or None without a GL compositing backend. Must be called on the
    /// compositor thread (the GL context is current there).
    abstract AcquireGlTexture: unit -> int option
    /// The last composited frame as top-down BGRA in CPU memory, reading it back
    /// from the GPU if rendering left it there. None without a framebuffer.
    abstract AcquireCpuFrame: unit -> byte[] option

/// The streaming side as the core sees it. All members are called on the
/// compositor thread.
type IStreamingSink =
    inherit IDisposable
    /// Some viewer is connected and wants frames.
    abstract HasConsumer: bool
    /// A web viewer endpoint is serving: the cursor is drawn client-side, so the
    /// core leaves it out of the composited frame when there is no local display.
    abstract ServesWebViewers: bool
    /// The encoder reads the GPU frame directly, so headless rendering may skip
    /// its CPU readback (AcquireCpuFrame still reads back on demand).
    abstract EncodesFromGpu: bool
    /// The frame source has a frame for viewers: either a fresh composite or a
    /// cadence tick. Rate limiting and consumer checks happen in the sink.
    abstract FrameReady: damage: FrameDamage -> unit
    /// The output is about to be resized and the GL backend rebuilt: release
    /// anything bound to the current GL texture.
    abstract BeginOutputResize: unit -> unit
    /// The output now has this size; recreate encoders to match.
    abstract OutputResized: width: int * height: int -> unit
    /// Current cursor presentation (called every composite; the sink dedups).
    abstract UpdateCursor: cursor: RemoteCursor -> unit
    /// The compositor moved the pointer itself (e.g. warp on focus change).
    abstract PointerWarped: x: int * y: int -> unit
    /// The desktop selection now holds this text.
    abstract ClipboardChanged: text: string -> unit
    /// Drain input/control messages received from viewers since the last poll.
    abstract PollInput: unit -> RemoteInput list
    /// Lines for the startup summary (printed with a "[compositor] " prefix).
    abstract Summary: string list

/// What a streaming implementation is given at startup.
type StreamingContext =
    { /// Full command line; the implementation reads its own switches.
      Argv: string[]
      Frames: IFrameSource }

/// Creates the sink when the command line enables streaming, otherwise None.
/// Supplied by the entry executable; the core never names an implementation.
type StreamingFactory = StreamingContext -> IStreamingSink option

/// A request to record the output to a video file.
type RecordingRequest =
    { /// Output file (.mp4; .h264/.264 keeps the raw Annex B stream).
      Path: string
      /// Constant output frame rate (frames are duplicated when nothing changed).
      Fps: int
      /// Region in output coordinates (x, y, width, height); None = whole output.
      /// Width/height are rounded down to even numbers.
      Crop: (int * int * int * int) option
      /// Constant-quality level, 0..51 lower is better (x264 crf, NVENC cq, VAAPI qp).
      Quality: int }

type RecordingResult =
    { Path: string
      Frames: int64
      DurationMs: int64 }

/// A running recording. Tick is called on the compositor thread.
type IRecording =
    /// Frames per second of the output.
    abstract Fps: int
    /// Called every main-loop iteration (and at least every frame interval);
    /// `composited` says whether a new frame was composited since the last tick.
    abstract Tick: composited: bool -> unit
    /// Stop capturing now; the returned task completes (off the compositor
    /// thread) once the file is finalized.
    abstract Stop: unit -> System.Threading.Tasks.Task<RecordingResult>

/// Starts a recording of the given frame source; raises on failure (bad args,
/// no encoder, unwritable path).
type RecorderFactory = RecordingRequest -> IFrameSource -> IRecording

/// Everything the entry executable plugs into Program.run for remote desktop.
type RemoteDesktopServices =
    { CreateStream: StreamingFactory
      StartRecording: RecorderFactory }

/// Services that never stream or record (standalone/test callers of Program.run).
let disabled: RemoteDesktopServices =
    { CreateStream = fun _ -> None
      StartRecording = fun _ _ -> failwith "recording is not available in this build" }
