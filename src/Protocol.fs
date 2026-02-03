/// Wayland Protocol - Declarative definitions
/// Code resembles the XML spec as closely as possible
module Composit.Protocol

open System
open System.Collections.Generic

// ============================================================================
// STYLE 1: Simple Records - Explicit, clear, mirrors XML structure
// ============================================================================

/// Argument types matching Wayland protocol
type ArgType =
    | Int                           // int32
    | Uint                          // uint32
    | Fixed                         // 24.8 fixed point
    | String                        // string (length-prefixed)
    | Object of iface: string       // object reference (nullable if empty)
    | NewId of iface: string        // new object id
    | Array                         // byte array
    | Fd                            // file descriptor

type Arg = { Name: string; Type: ArgType }
type Request = { Name: string; Opcode: int; Args: Arg list }
type Event = { Name: string; Opcode: int; Args: Arg list }
type EnumEntry = { Name: string; Value: uint32 }
type Enum = { Name: string; Entries: EnumEntry list }

type Interface = {
    Name: string
    Version: int
    Requests: Request list
    Events: Event list
    Enums: Enum list
}

// Minimal DSL helpers
let arg n t = { Name = n; Type = t }
let req opcode name args : Request = { Name = name; Opcode = opcode; Args = args }
let evt opcode name args : Event = { Name = name; Opcode = opcode; Args = args }
let entry name value : EnumEntry = { Name = name; Value = value }

// ============================================================================
// Core Wayland Protocol Definitions (wayland.xml)
// ============================================================================

let wl_display : Interface = {
    Name = "wl_display"; Version = 1
    Requests = [
        req 0 "sync" [ arg "callback" (NewId "wl_callback") ]
        req 1 "get_registry" [ arg "registry" (NewId "wl_registry") ]
    ]
    Events = [
        evt 0 "error" [ arg "object_id" (Object ""); arg "code" Uint; arg "message" String ]
        evt 1 "delete_id" [ arg "id" Uint ]
    ]
    Enums = [
        { Name = "error"; Entries = [
            entry "invalid_object" 0u; entry "invalid_method" 1u
            entry "no_memory" 2u; entry "implementation" 3u ] }
    ]
}

let wl_registry : Interface = {
    Name = "wl_registry"; Version = 1
    Requests = [
        req 0 "bind" [ arg "name" Uint; arg "id" (NewId "") ]
    ]
    Events = [
        evt 0 "global" [ arg "name" Uint; arg "interface" String; arg "version" Uint ]
        evt 1 "global_remove" [ arg "name" Uint ]
    ]
    Enums = []
}

let wl_callback : Interface = {
    Name = "wl_callback"; Version = 1
    Requests = []
    Events = [
        evt 0 "done" [ arg "callback_data" Uint ]
    ]
    Enums = []
}

let wl_compositor : Interface = {
    Name = "wl_compositor"; Version = 6
    Requests = [
        req 0 "create_surface" [ arg "id" (NewId "wl_surface") ]
        req 1 "create_region" [ arg "id" (NewId "wl_region") ]
    ]
    Events = []
    Enums = []
}

let wl_shm_pool : Interface = {
    Name = "wl_shm_pool"; Version = 2
    Requests = [
        req 0 "create_buffer" [
            arg "id" (NewId "wl_buffer"); arg "offset" Int
            arg "width" Int; arg "height" Int; arg "stride" Int; arg "format" Uint ]
        req 1 "destroy" []
        req 2 "resize" [ arg "size" Int ]
    ]
    Events = []
    Enums = []
}

let wl_shm : Interface = {
    Name = "wl_shm"; Version = 2
    Requests = [
        req 0 "create_pool" [ arg "id" (NewId "wl_shm_pool"); arg "fd" Fd; arg "size" Int ]
        req 1 "release" []
    ]
    Events = [
        evt 0 "format" [ arg "format" Uint ]
    ]
    Enums = [
        { Name = "error"; Entries = [
            entry "invalid_format" 0u; entry "invalid_stride" 1u; entry "invalid_fd" 2u ] }
        { Name = "format"; Entries = [
            entry "argb8888" 0u; entry "xrgb8888" 1u
            entry "c8" 0x20203843u; entry "rgb332" 0x38424752u
            entry "bgr233" 0x38524742u; entry "xrgb4444" 0x32315258u ] }
    ]
}

let wl_buffer : Interface = {
    Name = "wl_buffer"; Version = 1
    Requests = [ req 0 "destroy" [] ]
    Events = [ evt 0 "release" [] ]
    Enums = []
}

let wl_surface : Interface = {
    Name = "wl_surface"; Version = 6
    Requests = [
        req 0 "destroy" []
        req 1 "attach" [ arg "buffer" (Object "wl_buffer"); arg "x" Int; arg "y" Int ]
        req 2 "damage" [ arg "x" Int; arg "y" Int; arg "width" Int; arg "height" Int ]
        req 3 "frame" [ arg "callback" (NewId "wl_callback") ]
        req 4 "set_opaque_region" [ arg "region" (Object "wl_region") ]
        req 5 "set_input_region" [ arg "region" (Object "wl_region") ]
        req 6 "commit" []
        req 7 "set_buffer_transform" [ arg "transform" Int ]
        req 8 "set_buffer_scale" [ arg "scale" Int ]
        req 9 "damage_buffer" [ arg "x" Int; arg "y" Int; arg "width" Int; arg "height" Int ]
        req 10 "offset" [ arg "x" Int; arg "y" Int ]
    ]
    Events = [
        evt 0 "enter" [ arg "output" (Object "wl_output") ]
        evt 1 "leave" [ arg "output" (Object "wl_output") ]
        evt 2 "preferred_buffer_scale" [ arg "factor" Int ]
        evt 3 "preferred_buffer_transform" [ arg "transform" Uint ]
    ]
    Enums = [
        { Name = "error"; Entries = [
            entry "invalid_scale" 0u; entry "invalid_transform" 1u
            entry "invalid_size" 2u; entry "invalid_offset" 3u ] }
    ]
}

let wl_region : Interface = {
    Name = "wl_region"; Version = 1
    Requests = [
        req 0 "destroy" []
        req 1 "add" [ arg "x" Int; arg "y" Int; arg "width" Int; arg "height" Int ]
        req 2 "subtract" [ arg "x" Int; arg "y" Int; arg "width" Int; arg "height" Int ]
    ]
    Events = []
    Enums = []
}

let wl_seat : Interface = {
    Name = "wl_seat"; Version = 9
    Requests = [
        req 0 "get_pointer" [ arg "id" (NewId "wl_pointer") ]
        req 1 "get_keyboard" [ arg "id" (NewId "wl_keyboard") ]
        req 2 "get_touch" [ arg "id" (NewId "wl_touch") ]
        req 3 "release" []
    ]
    Events = [
        evt 0 "capabilities" [ arg "capabilities" Uint ]
        evt 1 "name" [ arg "name" String ]
    ]
    Enums = [
        { Name = "capability"; Entries = [
            entry "pointer" 1u; entry "keyboard" 2u; entry "touch" 4u ] }
    ]
}

let wl_output : Interface = {
    Name = "wl_output"; Version = 4
    Requests = [ req 0 "release" [] ]
    Events = [
        evt 0 "geometry" [
            arg "x" Int; arg "y" Int; arg "physical_width" Int; arg "physical_height" Int
            arg "subpixel" Int; arg "make" String; arg "model" String; arg "transform" Int ]
        evt 1 "mode" [ arg "flags" Uint; arg "width" Int; arg "height" Int; arg "refresh" Int ]
        evt 2 "done" []
        evt 3 "scale" [ arg "factor" Int ]
        evt 4 "name" [ arg "name" String ]
        evt 5 "description" [ arg "description" String ]
    ]
    Enums = []
}

// ============================================================================
// XDG Shell Protocol Definitions (xdg-shell.xml)
// ============================================================================

let xdg_wm_base : Interface = {
    Name = "xdg_wm_base"; Version = 6
    Requests = [
        req 0 "destroy" []
        req 1 "create_positioner" [ arg "id" (NewId "xdg_positioner") ]
        req 2 "get_xdg_surface" [ arg "id" (NewId "xdg_surface"); arg "surface" (Object "wl_surface") ]
        req 3 "pong" [ arg "serial" Uint ]
    ]
    Events = [
        evt 0 "ping" [ arg "serial" Uint ]
    ]
    Enums = [
        { Name = "error"; Entries = [
            entry "role" 0u; entry "defunct_surfaces" 1u
            entry "not_the_topmost_popup" 2u; entry "invalid_popup_parent" 3u
            entry "invalid_surface_state" 4u; entry "invalid_positioner" 5u
            entry "unresponsive" 6u ] }
    ]
}

let xdg_positioner : Interface = {
    Name = "xdg_positioner"; Version = 6
    Requests = [
        req 0 "destroy" []
        req 1 "set_size" [ arg "width" Int; arg "height" Int ]
        req 2 "set_anchor_rect" [ arg "x" Int; arg "y" Int; arg "width" Int; arg "height" Int ]
        req 3 "set_anchor" [ arg "anchor" Uint ]
        req 4 "set_gravity" [ arg "gravity" Uint ]
        req 5 "set_constraint_adjustment" [ arg "constraint_adjustment" Uint ]
        req 6 "set_offset" [ arg "x" Int; arg "y" Int ]
        req 7 "set_reactive" []
        req 8 "set_parent_size" [ arg "parent_width" Int; arg "parent_height" Int ]
        req 9 "set_parent_configure" [ arg "serial" Uint ]
    ]
    Events = []
    Enums = []
}

let xdg_surface : Interface = {
    Name = "xdg_surface"; Version = 6
    Requests = [
        req 0 "destroy" []
        req 1 "get_toplevel" [ arg "id" (NewId "xdg_toplevel") ]
        req 2 "get_popup" [ arg "id" (NewId "xdg_popup"); arg "parent" (Object "xdg_surface"); arg "positioner" (Object "xdg_positioner") ]
        req 3 "set_window_geometry" [ arg "x" Int; arg "y" Int; arg "width" Int; arg "height" Int ]
        req 4 "ack_configure" [ arg "serial" Uint ]
    ]
    Events = [
        evt 0 "configure" [ arg "serial" Uint ]
    ]
    Enums = [
        { Name = "error"; Entries = [
            entry "not_constructed" 1u; entry "already_constructed" 2u; entry "unconfigured_buffer" 3u ] }
    ]
}

let xdg_toplevel : Interface = {
    Name = "xdg_toplevel"; Version = 6
    Requests = [
        req 0 "destroy" []
        req 1 "set_parent" [ arg "parent" (Object "xdg_toplevel") ]
        req 2 "set_title" [ arg "title" String ]
        req 3 "set_app_id" [ arg "app_id" String ]
        req 4 "show_window_menu" [ arg "seat" (Object "wl_seat"); arg "serial" Uint; arg "x" Int; arg "y" Int ]
        req 5 "move" [ arg "seat" (Object "wl_seat"); arg "serial" Uint ]
        req 6 "resize" [ arg "seat" (Object "wl_seat"); arg "serial" Uint; arg "edges" Uint ]
        req 7 "set_max_size" [ arg "width" Int; arg "height" Int ]
        req 8 "set_min_size" [ arg "width" Int; arg "height" Int ]
        req 9 "set_maximized" []
        req 10 "unset_maximized" []
        req 11 "set_fullscreen" [ arg "output" (Object "wl_output") ]
        req 12 "unset_fullscreen" []
        req 13 "set_minimized" []
    ]
    Events = [
        evt 0 "configure" [ arg "width" Int; arg "height" Int; arg "states" Array ]
        evt 1 "close" []
        evt 2 "configure_bounds" [ arg "width" Int; arg "height" Int ]
        evt 3 "wm_capabilities" [ arg "capabilities" Array ]
    ]
    Enums = [
        { Name = "state"; Entries = [
            entry "maximized" 1u; entry "fullscreen" 2u; entry "resizing" 3u
            entry "activated" 4u; entry "tiled_left" 5u; entry "tiled_right" 6u
            entry "tiled_top" 7u; entry "tiled_bottom" 8u; entry "suspended" 9u ] }
        { Name = "wm_capabilities"; Entries = [
            entry "window_menu" 1u; entry "maximize" 2u; entry "fullscreen" 3u; entry "minimize" 4u ] }
    ]
}

let xdg_popup : Interface = {
    Name = "xdg_popup"; Version = 6
    Requests = [
        req 0 "destroy" []
        req 1 "grab" [ arg "seat" (Object "wl_seat"); arg "serial" Uint ]
        req 2 "reposition" [ arg "positioner" (Object "xdg_positioner"); arg "token" Uint ]
    ]
    Events = [
        evt 0 "configure" [ arg "x" Int; arg "y" Int; arg "width" Int; arg "height" Int ]
        evt 1 "popup_done" []
        evt 2 "repositioned" [ arg "token" Uint ]
    ]
    Enums = []
}

// ============================================================================
// Protocol Registry
// ============================================================================

let allInterfaces = [
    wl_display; wl_registry; wl_callback; wl_compositor
    wl_shm_pool; wl_shm; wl_buffer; wl_surface; wl_region
    wl_seat; wl_output
    xdg_wm_base; xdg_positioner; xdg_surface; xdg_toplevel; xdg_popup
]

let interfaceByName =
    allInterfaces |> List.map (fun i -> i.Name, i) |> Map.ofList


// ============================================================================
// STYLE 2: Discriminated Unions for Type-Safe Messages
// For actual request/event handling with pattern matching
// ============================================================================

module Messages =
    /// wl_display requests
    type WlDisplayRequest =
        | Sync of callbackId: uint32
        | GetRegistry of registryId: uint32

    type WlDisplayEvent =
        | Error of objectId: uint32 * code: uint32 * message: string
        | DeleteId of id: uint32

    /// wl_registry
    type WlRegistryRequest =
        | Bind of name: uint32 * iface: string * version: uint32 * newId: uint32

    type WlRegistryEvent =
        | Global of name: uint32 * iface: string * version: uint32
        | GlobalRemove of name: uint32

    /// wl_compositor
    type WlCompositorRequest =
        | CreateSurface of id: uint32
        | CreateRegion of id: uint32

    /// wl_surface
    type WlSurfaceRequest =
        | Destroy
        | Attach of buffer: uint32 option * x: int * y: int
        | Damage of x: int * y: int * width: int * height: int
        | Frame of callbackId: uint32
        | SetOpaqueRegion of region: uint32 option
        | SetInputRegion of region: uint32 option
        | Commit
        | SetBufferTransform of transform: int
        | SetBufferScale of scale: int
        | DamageBuffer of x: int * y: int * width: int * height: int
        | Offset of x: int * y: int

    type WlSurfaceEvent =
        | Enter of output: uint32
        | Leave of output: uint32

    /// wl_shm
    type WlShmRequest =
        | CreatePool of id: uint32 * fd: int * size: int
        | Release

    type WlShmEvent =
        | Format of format: uint32

    /// wl_shm_pool
    type WlShmPoolRequest =
        | CreateBuffer of id: uint32 * offset: int * width: int * height: int * stride: int * format: uint32
        | Destroy
        | Resize of size: int

    /// wl_buffer
    type WlBufferRequest = Destroy
    type WlBufferEvent = Release

    /// xdg_wm_base
    type XdgWmBaseRequest =
        | Destroy
        | CreatePositioner of id: uint32
        | GetXdgSurface of id: uint32 * surface: uint32
        | Pong of serial: uint32

    type XdgWmBaseEvent =
        | Ping of serial: uint32

    /// xdg_surface
    type XdgSurfaceRequest =
        | Destroy
        | GetToplevel of id: uint32
        | GetPopup of id: uint32 * parent: uint32 option * positioner: uint32
        | SetWindowGeometry of x: int * y: int * width: int * height: int
        | AckConfigure of serial: uint32

    type XdgSurfaceEvent =
        | Configure of serial: uint32

    /// xdg_toplevel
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

    type XdgToplevelEvent =
        | Configure of width: int * height: int * states: uint32 array
        | Close
        | ConfigureBounds of width: int * height: int


// ============================================================================
// Wire Protocol Encoding/Decoding
// ============================================================================

module Wire =
    open System.Buffers.Binary

    [<Struct>]
    type MessageHeader = { ObjectId: uint32; Size: uint16; Opcode: uint16 }

    let readHeader (span: ReadOnlySpan<byte>) =
        if span.Length < 8 then None
        else
            let objectId = BinaryPrimitives.ReadUInt32LittleEndian(span)
            let sizeOpcode = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4))
            Some { ObjectId = objectId; Size = uint16 (sizeOpcode >>> 16); Opcode = uint16 (sizeOpcode &&& 0xFFFFu) }

    let writeHeader (span: Span<byte>) (h: MessageHeader) =
        BinaryPrimitives.WriteUInt32LittleEndian(span, h.ObjectId)
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4), (uint32 h.Size <<< 16) ||| uint32 h.Opcode)

    let readInt (span: ReadOnlySpan<byte>) off = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(off)), off + 4
    let readUint (span: ReadOnlySpan<byte>) off = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off)), off + 4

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

    let readObject (span: ReadOnlySpan<byte>) off =
        let id, o = readUint span off
        id, o

    let readNullableObject (span: ReadOnlySpan<byte>) off =
        let id, o = readUint span off
        (if id = 0u then None else Some id), o

    let readNewId (span: ReadOnlySpan<byte>) off = readUint span off

    let readArray (span: ReadOnlySpan<byte>) off =
        let len, o = readUint span off
        let arr = span.Slice(o, int len).ToArray()
        arr, o + ((int len + 3) &&& ~~~3)

    let writeInt (span: Span<byte>) off v = BinaryPrimitives.WriteInt32LittleEndian(span.Slice(off), v); off + 4
    let writeUint (span: Span<byte>) off v = BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(off), v); off + 4

    let writeString (span: Span<byte>) off (s: string) =
        let bytes = Text.Encoding.UTF8.GetBytes(s + "\x00")
        let o = writeUint span off (uint32 bytes.Length)
        bytes.CopyTo(span.Slice(o))
        o + ((bytes.Length + 3) &&& ~~~3)

    let writeObject (span: Span<byte>) off v = writeUint span off (v |> Option.defaultValue 0u)

    let writeArray (span: Span<byte>) off (arr: byte[]) =
        let o = writeUint span off (uint32 arr.Length)
        arr.CopyTo(span.Slice(o))
        o + ((arr.Length + 3) &&& ~~~3)


// ============================================================================
// Object Registry
// ============================================================================

type ObjectType =
    | Display | Registry | Callback | Compositor | Surface | Region | Buffer
    | ShmPool | Shm | Seat | Keyboard | Pointer | Output
    | XdgWmBase | XdgSurface | XdgToplevel | XdgPopup | XdgPositioner
    | DataDeviceManager | Subcompositor

type WlObject = { Id: uint32; Type: ObjectType; Version: uint32; Data: obj }

type ObjectRegistry() =
    let objects = Dictionary<uint32, WlObject>()
    let mutable nextId = 2u  // 1 is reserved for wl_display

    member _.Add(t, v, d) =
        let id = nextId
        nextId <- nextId + 1u
        objects.[id] <- { Id = id; Type = t; Version = v; Data = d }
        id

    member _.AddAt(id, t, v, d) = objects.[id] <- { Id = id; Type = t; Version = v; Data = d }
    member _.Get(id) = match objects.TryGetValue(id) with true, v -> Some v | _ -> None
    member _.Remove(id) = objects.Remove(id) |> ignore
    member _.ByType(t) = objects.Values |> Seq.filter (fun o -> o.Type = t) |> Seq.toList
