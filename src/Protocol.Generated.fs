/// Auto-generated Wayland Protocol Types
/// Generated from wayland.xml and xdg-shell.xml
/// DO NOT EDIT - regenerate with: dotnet fsi tools/GenerateProtocol.fsx
module Composit.WlProtocol

open System

// Wire format helpers (inline to avoid circular dependency)
module private Wire =
    open System.Buffers.Binary

    [<Struct>]
    type MessageHeader = { ObjectId: uint32; Size: uint16; Opcode: uint16 }

    let readInt (span: ReadOnlySpan<byte>) off = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(off)), off + 4
    let readUint (span: ReadOnlySpan<byte>) off = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off)), off + 4
    let readNewId (span: ReadOnlySpan<byte>) off = readUint span off
    let readObject (span: ReadOnlySpan<byte>) off = readUint span off
    let readNullableObject (span: ReadOnlySpan<byte>) off =
        let id, o = readUint span off
        (if id = 0u then None else Some id), o
    let readString (span: ReadOnlySpan<byte>) off =
        let len, o = readUint span off
        let str = Text.Encoding.UTF8.GetString(span.Slice(o, int len - 1))
        str, o + ((int len + 3) &&& ~~~3)
    let readNullableString (span: ReadOnlySpan<byte>) off =
        let len, o = readUint span off
        if len = 0u then None, o
        else
            let str = Text.Encoding.UTF8.GetString(span.Slice(o, int len - 1))
            Some str, o + ((int len + 3) &&& ~~~3)
    let readArray (span: ReadOnlySpan<byte>) off =
        let len, o = readUint span off
        let arr = span.Slice(o, int len).ToArray()
        arr, o + ((int len + 3) &&& ~~~3)
    let writeHeader (span: Span<byte>) (h: MessageHeader) =
        BinaryPrimitives.WriteUInt32LittleEndian(span, h.ObjectId)
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4), (uint32 h.Size <<< 16) ||| uint32 h.Opcode)
    let writeInt (span: Span<byte>) off v = BinaryPrimitives.WriteInt32LittleEndian(span.Slice(off), v); off + 4
    let writeUint (span: Span<byte>) off v = BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(off), v); off + 4
    let writeString (span: Span<byte>) off (s: string) =
        let bytes = Text.Encoding.UTF8.GetBytes(s + "\x00")
        let o = writeUint span off (uint32 bytes.Length)
        bytes.CopyTo(span.Slice(o))
        o + ((bytes.Length + 3) &&& ~~~3)
    let writeArray (span: Span<byte>) off (arr: byte[]) =
        let o = writeUint span off (uint32 arr.Length)
        arr.CopyTo(span.Slice(o))
        o + ((arr.Length + 3) &&& ~~~3)

open Wire

// ============================================================================
// Enum Types
// ============================================================================

type WlDisplayError =
    | InvalidObject = 0u
    | InvalidMethod = 1u
    | NoMemory = 2u
    | Implementation = 3u

type WlShmError =
    | InvalidFormat = 0u
    | InvalidStride = 1u
    | InvalidFd = 2u

type WlShmFormat =
    | Argb8888 = 0u
    | Xrgb8888 = 1u
    | C8 = 538982467u
    | Rgb332 = 943867730u
    | Bgr233 = 944916290u
    | Xrgb4444 = 842093144u
    | Xbgr4444 = 842089048u
    | Rgbx4444 = 842094674u
    | Bgrx4444 = 842094658u
    | Argb4444 = 842093121u
    | Abgr4444 = 842089025u
    | Rgba4444 = 842088786u
    | Bgra4444 = 842088770u
    | Xrgb1555 = 892424792u
    | Xbgr1555 = 892420696u
    | Rgbx5551 = 892426322u
    | Bgrx5551 = 892426306u
    | Argb1555 = 892424769u
    | Abgr1555 = 892420673u
    | Rgba5551 = 892420434u
    | Bgra5551 = 892420418u
    | Rgb565 = 909199186u
    | Bgr565 = 909199170u
    | Rgb888 = 875710290u
    | Bgr888 = 875710274u
    | Xbgr8888 = 875709016u
    | Rgbx8888 = 875714642u
    | Bgrx8888 = 875714626u
    | Abgr8888 = 875708993u
    | Rgba8888 = 875708754u
    | Bgra8888 = 875708738u
    | Xrgb2101010 = 808669784u
    | Xbgr2101010 = 808665688u
    | Rgbx1010102 = 808671314u
    | Bgrx1010102 = 808671298u
    | Argb2101010 = 808669761u
    | Abgr2101010 = 808665665u
    | Rgba1010102 = 808665426u
    | Bgra1010102 = 808665410u
    | Yuyv = 1448695129u
    | Yvyu = 1431918169u
    | Uyvy = 1498831189u
    | Vyuy = 1498765654u
    | Ayuv = 1448433985u
    | Nv12 = 842094158u
    | Nv21 = 825382478u
    | Nv16 = 909203022u
    | Nv61 = 825644622u
    | Yuv410 = 961959257u
    | Yvu410 = 961893977u
    | Yuv411 = 825316697u
    | Yvu411 = 825316953u
    | Yuv420 = 842093913u
    | Yvu420 = 842094169u
    | Yuv422 = 909202777u
    | Yvu422 = 909203033u
    | Yuv444 = 875713881u
    | Yvu444 = 875714137u
    | R8 = 538982482u
    | R16 = 540422482u
    | Rg88 = 943212370u
    | Gr88 = 943215175u
    | Rg1616 = 842221394u
    | Gr1616 = 842224199u
    | Xrgb16161616f = 1211388504u
    | Xbgr16161616f = 1211384408u
    | Argb16161616f = 1211388481u
    | Abgr16161616f = 1211384385u
    | Xyuv8888 = 1448434008u
    | Vuy888 = 875713878u
    | Vuy101010 = 808670550u
    | Y210 = 808530521u
    | Y212 = 842084953u
    | Y216 = 909193817u
    | Y410 = 808531033u
    | Y412 = 842085465u
    | Y416 = 909194329u
    | Xvyu2101010 = 808670808u
    | Xvyu1216161616 = 909334104u
    | Xvyu16161616 = 942954072u
    | Y0l0 = 810299481u
    | X0l0 = 810299480u
    | Y0l2 = 843853913u
    | X0l2 = 843853912u
    | Yuv4208bit = 942691673u
    | Yuv42010bit = 808539481u
    | Xrgb8888A8 = 943805016u
    | Xbgr8888A8 = 943800920u
    | Rgbx8888A8 = 943806546u
    | Bgrx8888A8 = 943806530u
    | Rgb888A8 = 943798354u
    | Bgr888A8 = 943798338u
    | Rgb565A8 = 943797586u
    | Bgr565A8 = 943797570u
    | Nv24 = 875714126u
    | Nv42 = 842290766u
    | P210 = 808530512u
    | P010 = 808530000u
    | P012 = 842084432u
    | P016 = 909193296u
    | Axbxgxrx106106106106 = 808534593u
    | Nv15 = 892425806u
    | Q410 = 808531025u
    | Q401 = 825242705u
    | Xrgb16161616 = 942953048u
    | Xbgr16161616 = 942948952u
    | Argb16161616 = 942953025u
    | Abgr16161616 = 942948929u
    | C1 = 538980675u
    | C2 = 538980931u
    | C4 = 538981443u
    | D1 = 538980676u
    | D2 = 538980932u
    | D4 = 538981444u
    | D8 = 538982468u
    | R1 = 538980690u
    | R2 = 538980946u
    | R4 = 538981458u
    | R10 = 540029266u
    | R12 = 540160338u
    | Avuy8888 = 1498764865u
    | Xvuy8888 = 1498764888u
    | P030 = 808661072u
    | Rgb161616 = 942950226u
    | Bgr161616 = 942950210u
    | R16f = 1210064978u
    | Gr1616f = 1210077767u
    | Bgr161616f = 1213351746u
    | R32f = 1176510546u
    | Gr3232f = 1176523335u
    | Bgr323232f = 1179797314u
    | Abgr32323232f = 1178092097u
    | Nv20 = 808605262u
    | Nv30 = 808670798u
    | S010 = 808530003u
    | S210 = 808530515u
    | S410 = 808531027u
    | S012 = 842084435u
    | S212 = 842084947u
    | S412 = 842085459u
    | S016 = 909193299u
    | S216 = 909193811u
    | S416 = 909194323u

type WlDataOfferError =
    | InvalidFinish = 0u
    | InvalidActionMask = 1u
    | InvalidAction = 2u
    | InvalidOffer = 3u

type WlDataSourceError =
    | InvalidActionMask = 0u
    | InvalidSource = 1u

type WlDataDeviceError =
    | Role = 0u
    | UsedSource = 1u

[<Flags>]
type WlDataDeviceManagerDndAction =
    | None = 0u
    | Copy = 1u
    | Move = 2u
    | Ask = 4u

type WlShellError =
    | Role = 0u

[<Flags>]
type WlShellSurfaceResize =
    | None = 0u
    | Top = 1u
    | Bottom = 2u
    | Left = 4u
    | TopLeft = 5u
    | BottomLeft = 6u
    | Right = 8u
    | TopRight = 9u
    | BottomRight = 10u

[<Flags>]
type WlShellSurfaceTransient =
    | Inactive = 1u

type WlShellSurfaceFullscreenMethod =
    | Default = 0u
    | Scale = 1u
    | Driver = 2u
    | Fill = 3u

type WlSurfaceError =
    | InvalidScale = 0u
    | InvalidTransform = 1u
    | InvalidSize = 2u
    | InvalidOffset = 3u
    | DefunctRoleObject = 4u

[<Flags>]
type WlSeatCapability =
    | Pointer = 1u
    | Keyboard = 2u
    | Touch = 4u

type WlSeatError =
    | MissingCapability = 0u

type WlPointerError =
    | Role = 0u

type WlPointerButtonState =
    | Released = 0u
    | Pressed = 1u

type WlPointerAxis =
    | VerticalScroll = 0u
    | HorizontalScroll = 1u

type WlPointerAxisSource =
    | Wheel = 0u
    | Finger = 1u
    | Continuous = 2u
    | WheelTilt = 3u

type WlPointerAxisRelativeDirection =
    | Identical = 0u
    | Inverted = 1u

type WlKeyboardKeymapFormat =
    | NoKeymap = 0u
    | XkbV1 = 1u

type WlKeyboardKeyState =
    | Released = 0u
    | Pressed = 1u
    | Repeated = 2u

type WlOutputSubpixel =
    | Unknown = 0u
    | None = 1u
    | HorizontalRgb = 2u
    | HorizontalBgr = 3u
    | VerticalRgb = 4u
    | VerticalBgr = 5u

type WlOutputTransform =
    | Normal = 0u
    | _90 = 1u
    | _180 = 2u
    | _270 = 3u
    | Flipped = 4u
    | Flipped90 = 5u
    | Flipped180 = 6u
    | Flipped270 = 7u

[<Flags>]
type WlOutputMode =
    | Current = 1u
    | Preferred = 2u

type WlSubcompositorError =
    | BadSurface = 0u
    | BadParent = 1u

type WlSubsurfaceError =
    | BadSurface = 0u

type XdgWmBaseError =
    | Role = 0u
    | DefunctSurfaces = 1u
    | NotTheTopmostPopup = 2u
    | InvalidPopupParent = 3u
    | InvalidSurfaceState = 4u
    | InvalidPositioner = 5u
    | Unresponsive = 6u

type XdgPositionerError =
    | InvalidInput = 0u

type XdgPositionerAnchor =
    | None = 0u
    | Top = 1u
    | Bottom = 2u
    | Left = 3u
    | Right = 4u
    | TopLeft = 5u
    | BottomLeft = 6u
    | TopRight = 7u
    | BottomRight = 8u

type XdgPositionerGravity =
    | None = 0u
    | Top = 1u
    | Bottom = 2u
    | Left = 3u
    | Right = 4u
    | TopLeft = 5u
    | BottomLeft = 6u
    | TopRight = 7u
    | BottomRight = 8u

[<Flags>]
type XdgPositionerConstraintAdjustment =
    | None = 0u
    | SlideX = 1u
    | SlideY = 2u
    | FlipX = 4u
    | FlipY = 8u
    | ResizeX = 16u
    | ResizeY = 32u

type XdgSurfaceError =
    | NotConstructed = 1u
    | AlreadyConstructed = 2u
    | UnconfiguredBuffer = 3u
    | InvalidSerial = 4u
    | InvalidSize = 5u
    | DefunctRoleObject = 6u

type XdgToplevelError =
    | InvalidResizeEdge = 0u
    | InvalidParent = 1u
    | InvalidSize = 2u

type XdgToplevelResizeEdge =
    | None = 0u
    | Top = 1u
    | Bottom = 2u
    | Left = 4u
    | TopLeft = 5u
    | BottomLeft = 6u
    | Right = 8u
    | TopRight = 9u
    | BottomRight = 10u

type XdgToplevelState =
    | Maximized = 1u
    | Fullscreen = 2u
    | Resizing = 3u
    | Activated = 4u
    | TiledLeft = 5u
    | TiledRight = 6u
    | TiledTop = 7u
    | TiledBottom = 8u
    | Suspended = 9u
    | ConstrainedLeft = 10u
    | ConstrainedRight = 11u
    | ConstrainedTop = 12u
    | ConstrainedBottom = 13u

type XdgToplevelWmCapabilities =
    | WindowMenu = 1u
    | Maximize = 2u
    | Fullscreen = 3u
    | Minimize = 4u

type XdgPopupError =
    | InvalidGrab = 0u

// ============================================================================
// Request Types (Client -> Server)
// ============================================================================

type WlDisplayRequest =
    | Sync of callback: uint32
    | GetRegistry of registry: uint32

type WlRegistryRequest =
    | Bind of name: uint32 * id: uint32

type WlCompositorRequest =
    | CreateSurface of id: uint32
    | CreateRegion of id: uint32

type WlShmPoolRequest =
    | CreateBuffer of id: uint32 * offset: int * width: int * height: int * stride: int * format: uint32
    | Destroy
    | Resize of size: int

type WlShmRequest =
    | CreatePool of id: uint32 * fd: int * size: int
    | Release

type WlBufferRequest =
    | Destroy

type WlDataOfferRequest =
    | Accept of serial: uint32 * mimeType: string option
    | Receive of mimeType: string * fd: int
    | Destroy
    | Finish
    | SetActions of dndActions: uint32 * preferredAction: uint32

type WlDataSourceRequest =
    | Offer of mimeType: string
    | Destroy
    | SetActions of dndActions: uint32

type WlDataDeviceRequest =
    | StartDrag of source: uint32 option * origin: uint32 * icon: uint32 option * serial: uint32
    | SetSelection of source: uint32 option * serial: uint32
    | Release

type WlDataDeviceManagerRequest =
    | CreateDataSource of id: uint32
    | GetDataDevice of id: uint32 * seat: uint32

type WlShellRequest =
    | GetShellSurface of id: uint32 * surface: uint32

type WlShellSurfaceRequest =
    | Pong of serial: uint32
    | Move of seat: uint32 * serial: uint32
    | Resize of seat: uint32 * serial: uint32 * edges: uint32
    | SetToplevel
    | SetTransient of parent: uint32 * x: int * y: int * flags: uint32
    | SetFullscreen of method: uint32 * framerate: uint32 * output: uint32 option
    | SetPopup of seat: uint32 * serial: uint32 * parent: uint32 * x: int * y: int * flags: uint32
    | SetMaximized of output: uint32 option
    | SetTitle of title: string
    | SetClass of class_: string

type WlSurfaceRequest =
    | Destroy
    | Attach of buffer: uint32 option * x: int * y: int
    | Damage of x: int * y: int * width: int * height: int
    | Frame of callback: uint32
    | SetOpaqueRegion of region: uint32 option
    | SetInputRegion of region: uint32 option
    | Commit
    | SetBufferTransform of transform: int
    | SetBufferScale of scale: int
    | DamageBuffer of x: int * y: int * width: int * height: int
    | Offset of x: int * y: int

type WlSeatRequest =
    | GetPointer of id: uint32
    | GetKeyboard of id: uint32
    | GetTouch of id: uint32
    | Release

type WlPointerRequest =
    | SetCursor of serial: uint32 * surface: uint32 option * hotspotX: int * hotspotY: int
    | Release

type WlKeyboardRequest =
    | Release

type WlTouchRequest =
    | Release

type WlOutputRequest =
    | Release

type WlRegionRequest =
    | Destroy
    | Add of x: int * y: int * width: int * height: int
    | Subtract of x: int * y: int * width: int * height: int

type WlSubcompositorRequest =
    | Destroy
    | GetSubsurface of id: uint32 * surface: uint32 * parent: uint32

type WlSubsurfaceRequest =
    | Destroy
    | SetPosition of x: int * y: int
    | PlaceAbove of sibling: uint32
    | PlaceBelow of sibling: uint32
    | SetSync
    | SetDesync

type WlFixesRequest =
    | Destroy
    | DestroyRegistry of registry: uint32

type XdgWmBaseRequest =
    | Destroy
    | CreatePositioner of id: uint32
    | GetXdgSurface of id: uint32 * surface: uint32
    | Pong of serial: uint32

type XdgPositionerRequest =
    | Destroy
    | SetSize of width: int * height: int
    | SetAnchorRect of x: int * y: int * width: int * height: int
    | SetAnchor of anchor: uint32
    | SetGravity of gravity: uint32
    | SetConstraintAdjustment of constraintAdjustment: uint32
    | SetOffset of x: int * y: int
    | SetReactive
    | SetParentSize of parentWidth: int * parentHeight: int
    | SetParentConfigure of serial: uint32

type XdgSurfaceRequest =
    | Destroy
    | GetToplevel of id: uint32
    | GetPopup of id: uint32 * parent: uint32 option * positioner: uint32
    | SetWindowGeometry of x: int * y: int * width: int * height: int
    | AckConfigure of serial: uint32

type XdgToplevelRequest =
    | Destroy
    | SetParent of parent: uint32 option
    | SetTitle of title: string
    | SetAppId of appId: string
    | ShowWindowMenu of seat: uint32 * serial: uint32 * x: int * y: int
    | Move of seat: uint32 * serial: uint32
    | Resize of seat: uint32 * serial: uint32 * edges: uint32
    | SetMaxSize of width: int * height: int
    | SetMinSize of width: int * height: int
    | SetMaximized
    | UnsetMaximized
    | SetFullscreen of output: uint32 option
    | UnsetFullscreen
    | SetMinimized

type XdgPopupRequest =
    | Destroy
    | Grab of seat: uint32 * serial: uint32
    | Reposition of positioner: uint32 * token: uint32

// ============================================================================
// Event Types (Server -> Client)
// ============================================================================

type WlDisplayEvent =
    | Error of objectId: uint32 * code: uint32 * message: string
    | DeleteId of id: uint32

type WlRegistryEvent =
    | Global of name: uint32 * interface_: string * version: uint32
    | GlobalRemove of name: uint32

type WlCallbackEvent =
    | Done of callbackData: uint32

type WlShmEvent =
    | Format of format: uint32

type WlBufferEvent =
    | Release

type WlDataOfferEvent =
    | Offer of mimeType: string
    | SourceActions of sourceActions: uint32
    | Action of dndAction: uint32

type WlDataSourceEvent =
    | Target of mimeType: string option
    | Send of mimeType: string * fd: int
    | Cancelled
    | DndDropPerformed
    | DndFinished
    | Action of dndAction: uint32

type WlDataDeviceEvent =
    | DataOffer of id: uint32
    | Enter of serial: uint32 * surface: uint32 * x: int * y: int * id: uint32 option
    | Leave
    | Motion of time: uint32 * x: int * y: int
    | Drop
    | Selection of id: uint32 option

type WlShellSurfaceEvent =
    | Ping of serial: uint32
    | Configure of edges: uint32 * width: int * height: int
    | PopupDone

type WlSurfaceEvent =
    | Enter of output: uint32
    | Leave of output: uint32
    | PreferredBufferScale of factor: int
    | PreferredBufferTransform of transform: uint32

type WlSeatEvent =
    | Capabilities of capabilities: uint32
    | Name of name: string

type WlPointerEvent =
    | Enter of serial: uint32 * surface: uint32 * surfaceX: int * surfaceY: int
    | Leave of serial: uint32 * surface: uint32
    | Motion of time: uint32 * surfaceX: int * surfaceY: int
    | Button of serial: uint32 * time: uint32 * button: uint32 * state: uint32
    | Axis of time: uint32 * axis: uint32 * value: int
    | Frame
    | AxisSource of axisSource: uint32
    | AxisStop of time: uint32 * axis: uint32
    | AxisDiscrete of axis: uint32 * discrete: int
    | AxisValue120 of axis: uint32 * value120: int
    | AxisRelativeDirection of axis: uint32 * direction: uint32

type WlKeyboardEvent =
    | Keymap of format: uint32 * fd: int * size: uint32
    | Enter of serial: uint32 * surface: uint32 * keys: byte[]
    | Leave of serial: uint32 * surface: uint32
    | Key of serial: uint32 * time: uint32 * key: uint32 * state: uint32
    | Modifiers of serial: uint32 * modsDepressed: uint32 * modsLatched: uint32 * modsLocked: uint32 * group: uint32
    | RepeatInfo of rate: int * delay: int

type WlTouchEvent =
    | Down of serial: uint32 * time: uint32 * surface: uint32 * id: int * x: int * y: int
    | Up of serial: uint32 * time: uint32 * id: int
    | Motion of time: uint32 * id: int * x: int * y: int
    | Frame
    | Cancel
    | Shape of id: int * major: int * minor: int
    | Orientation of id: int * orientation: int

type WlOutputEvent =
    | Geometry of x: int * y: int * physicalWidth: int * physicalHeight: int * subpixel: int * make: string * model: string * transform: int
    | Mode of flags: uint32 * width: int * height: int * refresh: int
    | Done
    | Scale of factor: int
    | Name of name: string
    | Description of description: string

type XdgWmBaseEvent =
    | Ping of serial: uint32

type XdgSurfaceEvent =
    | Configure of serial: uint32

type XdgToplevelEvent =
    | Configure of width: int * height: int * states: byte[]
    | Close
    | ConfigureBounds of width: int * height: int
    | WmCapabilities of capabilities: byte[]

type XdgPopupEvent =
    | Configure of x: int * y: int * width: int * height: int
    | PopupDone
    | Repositioned of token: uint32

// ============================================================================
// Request Decoders
// ============================================================================

let decodeWlDisplayRequest (payload: ReadOnlySpan<byte>) opcode : WlDisplayRequest option =
    match opcode with
    | 0 -> // sync
        let callback, off = readNewId payload 0
        Some (WlDisplayRequest.Sync(callback))
    | 1 -> // get_registry
        let registry, off = readNewId payload 0
        Some (WlDisplayRequest.GetRegistry(registry))
    | _ -> None

let decodeWlRegistryRequest (payload: ReadOnlySpan<byte>) opcode : WlRegistryRequest option =
    match opcode with
    | 0 -> // bind
        let name, off = readUint payload 0
        let id, off = readNewId payload off
        Some (WlRegistryRequest.Bind(name, id))
    | _ -> None

let decodeWlCompositorRequest (payload: ReadOnlySpan<byte>) opcode : WlCompositorRequest option =
    match opcode with
    | 0 -> // create_surface
        let id, off = readNewId payload 0
        Some (WlCompositorRequest.CreateSurface(id))
    | 1 -> // create_region
        let id, off = readNewId payload 0
        Some (WlCompositorRequest.CreateRegion(id))
    | _ -> None

let decodeWlShmPoolRequest (payload: ReadOnlySpan<byte>) opcode : WlShmPoolRequest option =
    match opcode with
    | 0 -> // create_buffer
        let id, off = readNewId payload 0
        let offset, off = readInt payload off
        let width, off = readInt payload off
        let height, off = readInt payload off
        let stride, off = readInt payload off
        let format, off = readUint payload off
        Some (WlShmPoolRequest.CreateBuffer(id, offset, width, height, stride, format))
    | 1 -> Some WlShmPoolRequest.Destroy
    | 2 -> // resize
        let size, off = readInt payload 0
        Some (WlShmPoolRequest.Resize(size))
    | _ -> None

let decodeWlShmRequest (payload: ReadOnlySpan<byte>) opcode : WlShmRequest option =
    match opcode with
    | 0 -> // create_pool
        let id, off = readNewId payload 0
        let fd = -1 // fd from ancillary data
        let size, off = readInt payload off
        Some (WlShmRequest.CreatePool(id, fd, size))
    | 1 -> Some WlShmRequest.Release
    | _ -> None

let decodeWlBufferRequest (payload: ReadOnlySpan<byte>) opcode : WlBufferRequest option =
    match opcode with
    | 0 -> Some WlBufferRequest.Destroy
    | _ -> None

let decodeWlDataOfferRequest (payload: ReadOnlySpan<byte>) opcode : WlDataOfferRequest option =
    match opcode with
    | 0 -> // accept
        let serial, off = readUint payload 0
        let mimeType, off = readNullableString payload off
        Some (WlDataOfferRequest.Accept(serial, mimeType))
    | 1 -> // receive
        let mimeType, off = readString payload 0
        let fd = -1 // fd from ancillary data
        Some (WlDataOfferRequest.Receive(mimeType, fd))
    | 2 -> Some WlDataOfferRequest.Destroy
    | 3 -> Some WlDataOfferRequest.Finish
    | 4 -> // set_actions
        let dndActions, off = readUint payload 0
        let preferredAction, off = readUint payload off
        Some (WlDataOfferRequest.SetActions(dndActions, preferredAction))
    | _ -> None

let decodeWlDataSourceRequest (payload: ReadOnlySpan<byte>) opcode : WlDataSourceRequest option =
    match opcode with
    | 0 -> // offer
        let mimeType, off = readString payload 0
        Some (WlDataSourceRequest.Offer(mimeType))
    | 1 -> Some WlDataSourceRequest.Destroy
    | 2 -> // set_actions
        let dndActions, off = readUint payload 0
        Some (WlDataSourceRequest.SetActions(dndActions))
    | _ -> None

let decodeWlDataDeviceRequest (payload: ReadOnlySpan<byte>) opcode : WlDataDeviceRequest option =
    match opcode with
    | 0 -> // start_drag
        let source, off = readNullableObject payload 0
        let origin, off = readObject payload off
        let icon, off = readNullableObject payload off
        let serial, off = readUint payload off
        Some (WlDataDeviceRequest.StartDrag(source, origin, icon, serial))
    | 1 -> // set_selection
        let source, off = readNullableObject payload 0
        let serial, off = readUint payload off
        Some (WlDataDeviceRequest.SetSelection(source, serial))
    | 2 -> Some WlDataDeviceRequest.Release
    | _ -> None

let decodeWlDataDeviceManagerRequest (payload: ReadOnlySpan<byte>) opcode : WlDataDeviceManagerRequest option =
    match opcode with
    | 0 -> // create_data_source
        let id, off = readNewId payload 0
        Some (WlDataDeviceManagerRequest.CreateDataSource(id))
    | 1 -> // get_data_device
        let id, off = readNewId payload 0
        let seat, off = readObject payload off
        Some (WlDataDeviceManagerRequest.GetDataDevice(id, seat))
    | _ -> None

let decodeWlShellRequest (payload: ReadOnlySpan<byte>) opcode : WlShellRequest option =
    match opcode with
    | 0 -> // get_shell_surface
        let id, off = readNewId payload 0
        let surface, off = readObject payload off
        Some (WlShellRequest.GetShellSurface(id, surface))
    | _ -> None

let decodeWlShellSurfaceRequest (payload: ReadOnlySpan<byte>) opcode : WlShellSurfaceRequest option =
    match opcode with
    | 0 -> // pong
        let serial, off = readUint payload 0
        Some (WlShellSurfaceRequest.Pong(serial))
    | 1 -> // move
        let seat, off = readObject payload 0
        let serial, off = readUint payload off
        Some (WlShellSurfaceRequest.Move(seat, serial))
    | 2 -> // resize
        let seat, off = readObject payload 0
        let serial, off = readUint payload off
        let edges, off = readUint payload off
        Some (WlShellSurfaceRequest.Resize(seat, serial, edges))
    | 3 -> Some WlShellSurfaceRequest.SetToplevel
    | 4 -> // set_transient
        let parent, off = readObject payload 0
        let x, off = readInt payload off
        let y, off = readInt payload off
        let flags, off = readUint payload off
        Some (WlShellSurfaceRequest.SetTransient(parent, x, y, flags))
    | 5 -> // set_fullscreen
        let method, off = readUint payload 0
        let framerate, off = readUint payload off
        let output, off = readNullableObject payload off
        Some (WlShellSurfaceRequest.SetFullscreen(method, framerate, output))
    | 6 -> // set_popup
        let seat, off = readObject payload 0
        let serial, off = readUint payload off
        let parent, off = readObject payload off
        let x, off = readInt payload off
        let y, off = readInt payload off
        let flags, off = readUint payload off
        Some (WlShellSurfaceRequest.SetPopup(seat, serial, parent, x, y, flags))
    | 7 -> // set_maximized
        let output, off = readNullableObject payload 0
        Some (WlShellSurfaceRequest.SetMaximized(output))
    | 8 -> // set_title
        let title, off = readString payload 0
        Some (WlShellSurfaceRequest.SetTitle(title))
    | 9 -> // set_class
        let class_, off = readString payload 0
        Some (WlShellSurfaceRequest.SetClass(class_))
    | _ -> None

let decodeWlSurfaceRequest (payload: ReadOnlySpan<byte>) opcode : WlSurfaceRequest option =
    match opcode with
    | 0 -> Some WlSurfaceRequest.Destroy
    | 1 -> // attach
        let buffer, off = readNullableObject payload 0
        let x, off = readInt payload off
        let y, off = readInt payload off
        Some (WlSurfaceRequest.Attach(buffer, x, y))
    | 2 -> // damage
        let x, off = readInt payload 0
        let y, off = readInt payload off
        let width, off = readInt payload off
        let height, off = readInt payload off
        Some (WlSurfaceRequest.Damage(x, y, width, height))
    | 3 -> // frame
        let callback, off = readNewId payload 0
        Some (WlSurfaceRequest.Frame(callback))
    | 4 -> // set_opaque_region
        let region, off = readNullableObject payload 0
        Some (WlSurfaceRequest.SetOpaqueRegion(region))
    | 5 -> // set_input_region
        let region, off = readNullableObject payload 0
        Some (WlSurfaceRequest.SetInputRegion(region))
    | 6 -> Some WlSurfaceRequest.Commit
    | 7 -> // set_buffer_transform
        let transform, off = readInt payload 0
        Some (WlSurfaceRequest.SetBufferTransform(transform))
    | 8 -> // set_buffer_scale
        let scale, off = readInt payload 0
        Some (WlSurfaceRequest.SetBufferScale(scale))
    | 9 -> // damage_buffer
        let x, off = readInt payload 0
        let y, off = readInt payload off
        let width, off = readInt payload off
        let height, off = readInt payload off
        Some (WlSurfaceRequest.DamageBuffer(x, y, width, height))
    | 10 -> // offset
        let x, off = readInt payload 0
        let y, off = readInt payload off
        Some (WlSurfaceRequest.Offset(x, y))
    | _ -> None

let decodeWlSeatRequest (payload: ReadOnlySpan<byte>) opcode : WlSeatRequest option =
    match opcode with
    | 0 -> // get_pointer
        let id, off = readNewId payload 0
        Some (WlSeatRequest.GetPointer(id))
    | 1 -> // get_keyboard
        let id, off = readNewId payload 0
        Some (WlSeatRequest.GetKeyboard(id))
    | 2 -> // get_touch
        let id, off = readNewId payload 0
        Some (WlSeatRequest.GetTouch(id))
    | 3 -> Some WlSeatRequest.Release
    | _ -> None

let decodeWlPointerRequest (payload: ReadOnlySpan<byte>) opcode : WlPointerRequest option =
    match opcode with
    | 0 -> // set_cursor
        let serial, off = readUint payload 0
        let surface, off = readNullableObject payload off
        let hotspotX, off = readInt payload off
        let hotspotY, off = readInt payload off
        Some (WlPointerRequest.SetCursor(serial, surface, hotspotX, hotspotY))
    | 1 -> Some WlPointerRequest.Release
    | _ -> None

let decodeWlKeyboardRequest (payload: ReadOnlySpan<byte>) opcode : WlKeyboardRequest option =
    match opcode with
    | 0 -> Some WlKeyboardRequest.Release
    | _ -> None

let decodeWlTouchRequest (payload: ReadOnlySpan<byte>) opcode : WlTouchRequest option =
    match opcode with
    | 0 -> Some WlTouchRequest.Release
    | _ -> None

let decodeWlOutputRequest (payload: ReadOnlySpan<byte>) opcode : WlOutputRequest option =
    match opcode with
    | 0 -> Some WlOutputRequest.Release
    | _ -> None

let decodeWlRegionRequest (payload: ReadOnlySpan<byte>) opcode : WlRegionRequest option =
    match opcode with
    | 0 -> Some WlRegionRequest.Destroy
    | 1 -> // add
        let x, off = readInt payload 0
        let y, off = readInt payload off
        let width, off = readInt payload off
        let height, off = readInt payload off
        Some (WlRegionRequest.Add(x, y, width, height))
    | 2 -> // subtract
        let x, off = readInt payload 0
        let y, off = readInt payload off
        let width, off = readInt payload off
        let height, off = readInt payload off
        Some (WlRegionRequest.Subtract(x, y, width, height))
    | _ -> None

let decodeWlSubcompositorRequest (payload: ReadOnlySpan<byte>) opcode : WlSubcompositorRequest option =
    match opcode with
    | 0 -> Some WlSubcompositorRequest.Destroy
    | 1 -> // get_subsurface
        let id, off = readNewId payload 0
        let surface, off = readObject payload off
        let parent, off = readObject payload off
        Some (WlSubcompositorRequest.GetSubsurface(id, surface, parent))
    | _ -> None

let decodeWlSubsurfaceRequest (payload: ReadOnlySpan<byte>) opcode : WlSubsurfaceRequest option =
    match opcode with
    | 0 -> Some WlSubsurfaceRequest.Destroy
    | 1 -> // set_position
        let x, off = readInt payload 0
        let y, off = readInt payload off
        Some (WlSubsurfaceRequest.SetPosition(x, y))
    | 2 -> // place_above
        let sibling, off = readObject payload 0
        Some (WlSubsurfaceRequest.PlaceAbove(sibling))
    | 3 -> // place_below
        let sibling, off = readObject payload 0
        Some (WlSubsurfaceRequest.PlaceBelow(sibling))
    | 4 -> Some WlSubsurfaceRequest.SetSync
    | 5 -> Some WlSubsurfaceRequest.SetDesync
    | _ -> None

let decodeWlFixesRequest (payload: ReadOnlySpan<byte>) opcode : WlFixesRequest option =
    match opcode with
    | 0 -> Some WlFixesRequest.Destroy
    | 1 -> // destroy_registry
        let registry, off = readObject payload 0
        Some (WlFixesRequest.DestroyRegistry(registry))
    | _ -> None

let decodeXdgWmBaseRequest (payload: ReadOnlySpan<byte>) opcode : XdgWmBaseRequest option =
    match opcode with
    | 0 -> Some XdgWmBaseRequest.Destroy
    | 1 -> // create_positioner
        let id, off = readNewId payload 0
        Some (XdgWmBaseRequest.CreatePositioner(id))
    | 2 -> // get_xdg_surface
        let id, off = readNewId payload 0
        let surface, off = readObject payload off
        Some (XdgWmBaseRequest.GetXdgSurface(id, surface))
    | 3 -> // pong
        let serial, off = readUint payload 0
        Some (XdgWmBaseRequest.Pong(serial))
    | _ -> None

let decodeXdgPositionerRequest (payload: ReadOnlySpan<byte>) opcode : XdgPositionerRequest option =
    match opcode with
    | 0 -> Some XdgPositionerRequest.Destroy
    | 1 -> // set_size
        let width, off = readInt payload 0
        let height, off = readInt payload off
        Some (XdgPositionerRequest.SetSize(width, height))
    | 2 -> // set_anchor_rect
        let x, off = readInt payload 0
        let y, off = readInt payload off
        let width, off = readInt payload off
        let height, off = readInt payload off
        Some (XdgPositionerRequest.SetAnchorRect(x, y, width, height))
    | 3 -> // set_anchor
        let anchor, off = readUint payload 0
        Some (XdgPositionerRequest.SetAnchor(anchor))
    | 4 -> // set_gravity
        let gravity, off = readUint payload 0
        Some (XdgPositionerRequest.SetGravity(gravity))
    | 5 -> // set_constraint_adjustment
        let constraintAdjustment, off = readUint payload 0
        Some (XdgPositionerRequest.SetConstraintAdjustment(constraintAdjustment))
    | 6 -> // set_offset
        let x, off = readInt payload 0
        let y, off = readInt payload off
        Some (XdgPositionerRequest.SetOffset(x, y))
    | 7 -> Some XdgPositionerRequest.SetReactive
    | 8 -> // set_parent_size
        let parentWidth, off = readInt payload 0
        let parentHeight, off = readInt payload off
        Some (XdgPositionerRequest.SetParentSize(parentWidth, parentHeight))
    | 9 -> // set_parent_configure
        let serial, off = readUint payload 0
        Some (XdgPositionerRequest.SetParentConfigure(serial))
    | _ -> None

let decodeXdgSurfaceRequest (payload: ReadOnlySpan<byte>) opcode : XdgSurfaceRequest option =
    match opcode with
    | 0 -> Some XdgSurfaceRequest.Destroy
    | 1 -> // get_toplevel
        let id, off = readNewId payload 0
        Some (XdgSurfaceRequest.GetToplevel(id))
    | 2 -> // get_popup
        let id, off = readNewId payload 0
        let parent, off = readNullableObject payload off
        let positioner, off = readObject payload off
        Some (XdgSurfaceRequest.GetPopup(id, parent, positioner))
    | 3 -> // set_window_geometry
        let x, off = readInt payload 0
        let y, off = readInt payload off
        let width, off = readInt payload off
        let height, off = readInt payload off
        Some (XdgSurfaceRequest.SetWindowGeometry(x, y, width, height))
    | 4 -> // ack_configure
        let serial, off = readUint payload 0
        Some (XdgSurfaceRequest.AckConfigure(serial))
    | _ -> None

let decodeXdgToplevelRequest (payload: ReadOnlySpan<byte>) opcode : XdgToplevelRequest option =
    match opcode with
    | 0 -> Some XdgToplevelRequest.Destroy
    | 1 -> // set_parent
        let parent, off = readNullableObject payload 0
        Some (XdgToplevelRequest.SetParent(parent))
    | 2 -> // set_title
        let title, off = readString payload 0
        Some (XdgToplevelRequest.SetTitle(title))
    | 3 -> // set_app_id
        let appId, off = readString payload 0
        Some (XdgToplevelRequest.SetAppId(appId))
    | 4 -> // show_window_menu
        let seat, off = readObject payload 0
        let serial, off = readUint payload off
        let x, off = readInt payload off
        let y, off = readInt payload off
        Some (XdgToplevelRequest.ShowWindowMenu(seat, serial, x, y))
    | 5 -> // move
        let seat, off = readObject payload 0
        let serial, off = readUint payload off
        Some (XdgToplevelRequest.Move(seat, serial))
    | 6 -> // resize
        let seat, off = readObject payload 0
        let serial, off = readUint payload off
        let edges, off = readUint payload off
        Some (XdgToplevelRequest.Resize(seat, serial, edges))
    | 7 -> // set_max_size
        let width, off = readInt payload 0
        let height, off = readInt payload off
        Some (XdgToplevelRequest.SetMaxSize(width, height))
    | 8 -> // set_min_size
        let width, off = readInt payload 0
        let height, off = readInt payload off
        Some (XdgToplevelRequest.SetMinSize(width, height))
    | 9 -> Some XdgToplevelRequest.SetMaximized
    | 10 -> Some XdgToplevelRequest.UnsetMaximized
    | 11 -> // set_fullscreen
        let output, off = readNullableObject payload 0
        Some (XdgToplevelRequest.SetFullscreen(output))
    | 12 -> Some XdgToplevelRequest.UnsetFullscreen
    | 13 -> Some XdgToplevelRequest.SetMinimized
    | _ -> None

let decodeXdgPopupRequest (payload: ReadOnlySpan<byte>) opcode : XdgPopupRequest option =
    match opcode with
    | 0 -> Some XdgPopupRequest.Destroy
    | 1 -> // grab
        let seat, off = readObject payload 0
        let serial, off = readUint payload off
        Some (XdgPopupRequest.Grab(seat, serial))
    | 2 -> // reposition
        let positioner, off = readObject payload 0
        let token, off = readUint payload off
        Some (XdgPopupRequest.Reposition(positioner, token))
    | _ -> None

// ============================================================================
// Event Encoders
// ============================================================================

let encodeWlDisplayError (buf: Span<byte>) wlDisplayId objectId code message =
    writeHeader buf { ObjectId = wlDisplayId; Size = 0us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off objectId
    off <- writeUint buf off code
    off <- writeString buf off message
    writeHeader buf { ObjectId = wlDisplayId; Size = uint16 off; Opcode = 0us }
    off

let encodeWlDisplayDeleteId (buf: Span<byte>) wlDisplayId id =
    writeHeader buf { ObjectId = wlDisplayId; Size = 12us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off id
    12

let encodeWlRegistryGlobal (buf: Span<byte>) wlRegistryId name interface_ version =
    writeHeader buf { ObjectId = wlRegistryId; Size = 0us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off name
    off <- writeString buf off interface_
    off <- writeUint buf off version
    writeHeader buf { ObjectId = wlRegistryId; Size = uint16 off; Opcode = 0us }
    off

let encodeWlRegistryGlobalRemove (buf: Span<byte>) wlRegistryId name =
    writeHeader buf { ObjectId = wlRegistryId; Size = 12us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off name
    12

let encodeWlCallbackDone (buf: Span<byte>) wlCallbackId callbackData =
    writeHeader buf { ObjectId = wlCallbackId; Size = 12us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off callbackData
    12

let encodeWlShmFormat (buf: Span<byte>) wlShmId format =
    writeHeader buf { ObjectId = wlShmId; Size = 12us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off format
    12

let encodeWlBufferRelease (buf: Span<byte>) wlBufferId =
    writeHeader buf { ObjectId = wlBufferId; Size = 8us; Opcode = 0us }
    8

let encodeWlDataOfferOffer (buf: Span<byte>) wlDataOfferId mimeType =
    writeHeader buf { ObjectId = wlDataOfferId; Size = 0us; Opcode = 0us }
    let mutable off = 8
    off <- writeString buf off mimeType
    writeHeader buf { ObjectId = wlDataOfferId; Size = uint16 off; Opcode = 0us }
    off

let encodeWlDataOfferSourceActions (buf: Span<byte>) wlDataOfferId sourceActions =
    writeHeader buf { ObjectId = wlDataOfferId; Size = 12us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off sourceActions
    12

let encodeWlDataOfferAction (buf: Span<byte>) wlDataOfferId dndAction =
    writeHeader buf { ObjectId = wlDataOfferId; Size = 12us; Opcode = 2us }
    let mutable off = 8
    off <- writeUint buf off dndAction
    12

let encodeWlDataSourceTarget (buf: Span<byte>) wlDataSourceId mimeType =
    writeHeader buf { ObjectId = wlDataSourceId; Size = 0us; Opcode = 0us }
    let mutable off = 8
    off <- writeString buf off mimeType
    writeHeader buf { ObjectId = wlDataSourceId; Size = uint16 off; Opcode = 0us }
    off

let encodeWlDataSourceSend (buf: Span<byte>) wlDataSourceId mimeType fd =
    writeHeader buf { ObjectId = wlDataSourceId; Size = 0us; Opcode = 1us }
    let mutable off = 8
    off <- writeString buf off mimeType
    writeHeader buf { ObjectId = wlDataSourceId; Size = uint16 off; Opcode = 1us }
    off

let encodeWlDataSourceCancelled (buf: Span<byte>) wlDataSourceId =
    writeHeader buf { ObjectId = wlDataSourceId; Size = 8us; Opcode = 2us }
    8

let encodeWlDataSourceDndDropPerformed (buf: Span<byte>) wlDataSourceId =
    writeHeader buf { ObjectId = wlDataSourceId; Size = 8us; Opcode = 3us }
    8

let encodeWlDataSourceDndFinished (buf: Span<byte>) wlDataSourceId =
    writeHeader buf { ObjectId = wlDataSourceId; Size = 8us; Opcode = 4us }
    8

let encodeWlDataSourceAction (buf: Span<byte>) wlDataSourceId dndAction =
    writeHeader buf { ObjectId = wlDataSourceId; Size = 12us; Opcode = 5us }
    let mutable off = 8
    off <- writeUint buf off dndAction
    12

let encodeWlDataDeviceDataOffer (buf: Span<byte>) wlDataDeviceId id =
    writeHeader buf { ObjectId = wlDataDeviceId; Size = 12us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off id
    12

let encodeWlDataDeviceEnter (buf: Span<byte>) wlDataDeviceId serial surface x y id =
    writeHeader buf { ObjectId = wlDataDeviceId; Size = 28us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off surface
    off <- writeInt buf off x
    off <- writeInt buf off y
    off <- writeUint buf off id
    28

let encodeWlDataDeviceLeave (buf: Span<byte>) wlDataDeviceId =
    writeHeader buf { ObjectId = wlDataDeviceId; Size = 8us; Opcode = 2us }
    8

let encodeWlDataDeviceMotion (buf: Span<byte>) wlDataDeviceId time x y =
    writeHeader buf { ObjectId = wlDataDeviceId; Size = 20us; Opcode = 3us }
    let mutable off = 8
    off <- writeUint buf off time
    off <- writeInt buf off x
    off <- writeInt buf off y
    20

let encodeWlDataDeviceDrop (buf: Span<byte>) wlDataDeviceId =
    writeHeader buf { ObjectId = wlDataDeviceId; Size = 8us; Opcode = 4us }
    8

let encodeWlDataDeviceSelection (buf: Span<byte>) wlDataDeviceId id =
    writeHeader buf { ObjectId = wlDataDeviceId; Size = 12us; Opcode = 5us }
    let mutable off = 8
    off <- writeUint buf off id
    12

let encodeWlShellSurfacePing (buf: Span<byte>) wlShellSurfaceId serial =
    writeHeader buf { ObjectId = wlShellSurfaceId; Size = 12us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off serial
    12

let encodeWlShellSurfaceConfigure (buf: Span<byte>) wlShellSurfaceId edges width height =
    writeHeader buf { ObjectId = wlShellSurfaceId; Size = 20us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off edges
    off <- writeInt buf off width
    off <- writeInt buf off height
    20

let encodeWlShellSurfacePopupDone (buf: Span<byte>) wlShellSurfaceId =
    writeHeader buf { ObjectId = wlShellSurfaceId; Size = 8us; Opcode = 2us }
    8

let encodeWlSurfaceEnter (buf: Span<byte>) wlSurfaceId output =
    writeHeader buf { ObjectId = wlSurfaceId; Size = 12us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off output
    12

let encodeWlSurfaceLeave (buf: Span<byte>) wlSurfaceId output =
    writeHeader buf { ObjectId = wlSurfaceId; Size = 12us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off output
    12

let encodeWlSurfacePreferredBufferScale (buf: Span<byte>) wlSurfaceId factor =
    writeHeader buf { ObjectId = wlSurfaceId; Size = 12us; Opcode = 2us }
    let mutable off = 8
    off <- writeInt buf off factor
    12

let encodeWlSurfacePreferredBufferTransform (buf: Span<byte>) wlSurfaceId transform =
    writeHeader buf { ObjectId = wlSurfaceId; Size = 12us; Opcode = 3us }
    let mutable off = 8
    off <- writeUint buf off transform
    12

let encodeWlSeatCapabilities (buf: Span<byte>) wlSeatId capabilities =
    writeHeader buf { ObjectId = wlSeatId; Size = 12us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off capabilities
    12

let encodeWlSeatName (buf: Span<byte>) wlSeatId name =
    writeHeader buf { ObjectId = wlSeatId; Size = 0us; Opcode = 1us }
    let mutable off = 8
    off <- writeString buf off name
    writeHeader buf { ObjectId = wlSeatId; Size = uint16 off; Opcode = 1us }
    off

let encodeWlPointerEnter (buf: Span<byte>) wlPointerId serial surface surfaceX surfaceY =
    writeHeader buf { ObjectId = wlPointerId; Size = 24us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off surface
    off <- writeInt buf off surfaceX
    off <- writeInt buf off surfaceY
    24

let encodeWlPointerLeave (buf: Span<byte>) wlPointerId serial surface =
    writeHeader buf { ObjectId = wlPointerId; Size = 16us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off surface
    16

let encodeWlPointerMotion (buf: Span<byte>) wlPointerId time surfaceX surfaceY =
    writeHeader buf { ObjectId = wlPointerId; Size = 20us; Opcode = 2us }
    let mutable off = 8
    off <- writeUint buf off time
    off <- writeInt buf off surfaceX
    off <- writeInt buf off surfaceY
    20

let encodeWlPointerButton (buf: Span<byte>) wlPointerId serial time button state =
    writeHeader buf { ObjectId = wlPointerId; Size = 24us; Opcode = 3us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off time
    off <- writeUint buf off button
    off <- writeUint buf off state
    24

let encodeWlPointerAxis (buf: Span<byte>) wlPointerId time axis value =
    writeHeader buf { ObjectId = wlPointerId; Size = 20us; Opcode = 4us }
    let mutable off = 8
    off <- writeUint buf off time
    off <- writeUint buf off axis
    off <- writeInt buf off value
    20

let encodeWlPointerFrame (buf: Span<byte>) wlPointerId =
    writeHeader buf { ObjectId = wlPointerId; Size = 8us; Opcode = 5us }
    8

let encodeWlPointerAxisSource (buf: Span<byte>) wlPointerId axisSource =
    writeHeader buf { ObjectId = wlPointerId; Size = 12us; Opcode = 6us }
    let mutable off = 8
    off <- writeUint buf off axisSource
    12

let encodeWlPointerAxisStop (buf: Span<byte>) wlPointerId time axis =
    writeHeader buf { ObjectId = wlPointerId; Size = 16us; Opcode = 7us }
    let mutable off = 8
    off <- writeUint buf off time
    off <- writeUint buf off axis
    16

let encodeWlPointerAxisDiscrete (buf: Span<byte>) wlPointerId axis discrete =
    writeHeader buf { ObjectId = wlPointerId; Size = 16us; Opcode = 8us }
    let mutable off = 8
    off <- writeUint buf off axis
    off <- writeInt buf off discrete
    16

let encodeWlPointerAxisValue120 (buf: Span<byte>) wlPointerId axis value120 =
    writeHeader buf { ObjectId = wlPointerId; Size = 16us; Opcode = 9us }
    let mutable off = 8
    off <- writeUint buf off axis
    off <- writeInt buf off value120
    16

let encodeWlPointerAxisRelativeDirection (buf: Span<byte>) wlPointerId axis direction =
    writeHeader buf { ObjectId = wlPointerId; Size = 16us; Opcode = 10us }
    let mutable off = 8
    off <- writeUint buf off axis
    off <- writeUint buf off direction
    16

let encodeWlKeyboardKeymap (buf: Span<byte>) wlKeyboardId format fd size =
    writeHeader buf { ObjectId = wlKeyboardId; Size = 16us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off format
    off <- writeUint buf off size
    16

let encodeWlKeyboardEnter (buf: Span<byte>) wlKeyboardId serial surface keys =
    writeHeader buf { ObjectId = wlKeyboardId; Size = 0us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off surface
    off <- writeArray buf off keys
    writeHeader buf { ObjectId = wlKeyboardId; Size = uint16 off; Opcode = 1us }
    off

let encodeWlKeyboardLeave (buf: Span<byte>) wlKeyboardId serial surface =
    writeHeader buf { ObjectId = wlKeyboardId; Size = 16us; Opcode = 2us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off surface
    16

let encodeWlKeyboardKey (buf: Span<byte>) wlKeyboardId serial time key state =
    writeHeader buf { ObjectId = wlKeyboardId; Size = 24us; Opcode = 3us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off time
    off <- writeUint buf off key
    off <- writeUint buf off state
    24

let encodeWlKeyboardModifiers (buf: Span<byte>) wlKeyboardId serial modsDepressed modsLatched modsLocked group =
    writeHeader buf { ObjectId = wlKeyboardId; Size = 28us; Opcode = 4us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off modsDepressed
    off <- writeUint buf off modsLatched
    off <- writeUint buf off modsLocked
    off <- writeUint buf off group
    28

let encodeWlKeyboardRepeatInfo (buf: Span<byte>) wlKeyboardId rate delay =
    writeHeader buf { ObjectId = wlKeyboardId; Size = 16us; Opcode = 5us }
    let mutable off = 8
    off <- writeInt buf off rate
    off <- writeInt buf off delay
    16

let encodeWlTouchDown (buf: Span<byte>) wlTouchId serial time surface id x y =
    writeHeader buf { ObjectId = wlTouchId; Size = 32us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off time
    off <- writeUint buf off surface
    off <- writeInt buf off id
    off <- writeInt buf off x
    off <- writeInt buf off y
    32

let encodeWlTouchUp (buf: Span<byte>) wlTouchId serial time id =
    writeHeader buf { ObjectId = wlTouchId; Size = 20us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off serial
    off <- writeUint buf off time
    off <- writeInt buf off id
    20

let encodeWlTouchMotion (buf: Span<byte>) wlTouchId time id x y =
    writeHeader buf { ObjectId = wlTouchId; Size = 24us; Opcode = 2us }
    let mutable off = 8
    off <- writeUint buf off time
    off <- writeInt buf off id
    off <- writeInt buf off x
    off <- writeInt buf off y
    24

let encodeWlTouchFrame (buf: Span<byte>) wlTouchId =
    writeHeader buf { ObjectId = wlTouchId; Size = 8us; Opcode = 3us }
    8

let encodeWlTouchCancel (buf: Span<byte>) wlTouchId =
    writeHeader buf { ObjectId = wlTouchId; Size = 8us; Opcode = 4us }
    8

let encodeWlTouchShape (buf: Span<byte>) wlTouchId id major minor =
    writeHeader buf { ObjectId = wlTouchId; Size = 20us; Opcode = 5us }
    let mutable off = 8
    off <- writeInt buf off id
    off <- writeInt buf off major
    off <- writeInt buf off minor
    20

let encodeWlTouchOrientation (buf: Span<byte>) wlTouchId id orientation =
    writeHeader buf { ObjectId = wlTouchId; Size = 16us; Opcode = 6us }
    let mutable off = 8
    off <- writeInt buf off id
    off <- writeInt buf off orientation
    16

let encodeWlOutputGeometry (buf: Span<byte>) wlOutputId x y physicalWidth physicalHeight subpixel make model transform =
    writeHeader buf { ObjectId = wlOutputId; Size = 0us; Opcode = 0us }
    let mutable off = 8
    off <- writeInt buf off x
    off <- writeInt buf off y
    off <- writeInt buf off physicalWidth
    off <- writeInt buf off physicalHeight
    off <- writeInt buf off subpixel
    off <- writeString buf off make
    off <- writeString buf off model
    off <- writeInt buf off transform
    writeHeader buf { ObjectId = wlOutputId; Size = uint16 off; Opcode = 0us }
    off

let encodeWlOutputMode (buf: Span<byte>) wlOutputId flags width height refresh =
    writeHeader buf { ObjectId = wlOutputId; Size = 24us; Opcode = 1us }
    let mutable off = 8
    off <- writeUint buf off flags
    off <- writeInt buf off width
    off <- writeInt buf off height
    off <- writeInt buf off refresh
    24

let encodeWlOutputDone (buf: Span<byte>) wlOutputId =
    writeHeader buf { ObjectId = wlOutputId; Size = 8us; Opcode = 2us }
    8

let encodeWlOutputScale (buf: Span<byte>) wlOutputId factor =
    writeHeader buf { ObjectId = wlOutputId; Size = 12us; Opcode = 3us }
    let mutable off = 8
    off <- writeInt buf off factor
    12

let encodeWlOutputName (buf: Span<byte>) wlOutputId name =
    writeHeader buf { ObjectId = wlOutputId; Size = 0us; Opcode = 4us }
    let mutable off = 8
    off <- writeString buf off name
    writeHeader buf { ObjectId = wlOutputId; Size = uint16 off; Opcode = 4us }
    off

let encodeWlOutputDescription (buf: Span<byte>) wlOutputId description =
    writeHeader buf { ObjectId = wlOutputId; Size = 0us; Opcode = 5us }
    let mutable off = 8
    off <- writeString buf off description
    writeHeader buf { ObjectId = wlOutputId; Size = uint16 off; Opcode = 5us }
    off

let encodeXdgWmBasePing (buf: Span<byte>) xdgWmBaseId serial =
    writeHeader buf { ObjectId = xdgWmBaseId; Size = 12us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off serial
    12

let encodeXdgSurfaceConfigure (buf: Span<byte>) xdgSurfaceId serial =
    writeHeader buf { ObjectId = xdgSurfaceId; Size = 12us; Opcode = 0us }
    let mutable off = 8
    off <- writeUint buf off serial
    12

let encodeXdgToplevelConfigure (buf: Span<byte>) xdgToplevelId width height states =
    writeHeader buf { ObjectId = xdgToplevelId; Size = 0us; Opcode = 0us }
    let mutable off = 8
    off <- writeInt buf off width
    off <- writeInt buf off height
    off <- writeArray buf off states
    writeHeader buf { ObjectId = xdgToplevelId; Size = uint16 off; Opcode = 0us }
    off

let encodeXdgToplevelClose (buf: Span<byte>) xdgToplevelId =
    writeHeader buf { ObjectId = xdgToplevelId; Size = 8us; Opcode = 1us }
    8

let encodeXdgToplevelConfigureBounds (buf: Span<byte>) xdgToplevelId width height =
    writeHeader buf { ObjectId = xdgToplevelId; Size = 16us; Opcode = 2us }
    let mutable off = 8
    off <- writeInt buf off width
    off <- writeInt buf off height
    16

let encodeXdgToplevelWmCapabilities (buf: Span<byte>) xdgToplevelId capabilities =
    writeHeader buf { ObjectId = xdgToplevelId; Size = 0us; Opcode = 3us }
    let mutable off = 8
    off <- writeArray buf off capabilities
    writeHeader buf { ObjectId = xdgToplevelId; Size = uint16 off; Opcode = 3us }
    off

let encodeXdgPopupConfigure (buf: Span<byte>) xdgPopupId x y width height =
    writeHeader buf { ObjectId = xdgPopupId; Size = 24us; Opcode = 0us }
    let mutable off = 8
    off <- writeInt buf off x
    off <- writeInt buf off y
    off <- writeInt buf off width
    off <- writeInt buf off height
    24

let encodeXdgPopupPopupDone (buf: Span<byte>) xdgPopupId =
    writeHeader buf { ObjectId = xdgPopupId; Size = 8us; Opcode = 1us }
    8

let encodeXdgPopupRepositioned (buf: Span<byte>) xdgPopupId token =
    writeHeader buf { ObjectId = xdgPopupId; Size = 12us; Opcode = 2us }
    let mutable off = 8
    off <- writeUint buf off token
    12

