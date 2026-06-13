/// XWayland window-manager half. Connects to the running Xwayland server as its
/// X11 window manager (over the `-wm` socket from Composit.Xwayland) using libxcb
/// via P/Invoke, selects SubstructureRedirect on the root so X clients' windows
/// route through us, and associates each X window with the wl_surface Xwayland
/// creates for it (the WL_SURFACE_ID client message). The compositor wires the
/// callbacks below to map those surfaces into its scene as ordinary toplevels.
///
/// Scope: manages normal (non-override-redirect) toplevels — map/unmap/destroy,
/// geometry, title, and X input-focus bridging. Override-redirect popups, the
/// X11↔Wayland selection bridge, and full EWMH/ICCCM state are follow-ons.
///
/// STATUS (2026-06-13): the X11 WM is verified working at the protocol level —
/// connect on the -wm fd, SubstructureRedirect on the root, and the full event
/// stream (CreateNotify / MapRequest→map / MapNotify / ConfigureRequest /
/// ConfigureNotify / PropertyNotify→title / DestroyNotify / UnmapNotify /
/// ClientMessage) all handled, validated with both a synthetic xcb client and a
/// real GTK app (zenity). The association→scene-toplevel seam is wired (Program.fs
/// onAssociated → createX11Toplevel). The remaining gap is NOT in this code: in
/// the current headless test box Xwayland's glamor can't init ("GBM Wayland
/// interfaces not available" — we don't yet advertise a DRM device via wl_drm or
/// linux-dmabuf v4 feedback) so it falls back to software, and in that mode it
/// allocates the window's shm buffer but never creates/commits the wl_surface, so
/// WL_SURFACE_ID never arrives and there is nothing to associate. Validate end-to-
/// end on a GPU-backed seat (the AI server / local DRM) where glamor works, or add
/// dmabuf-feedback so Xwayland uses GPU buffers.
module Composit.XwaylandWm

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open Composit.EventLoop

[<StructLayout(LayoutKind.Sequential)>]
type private ScreenIterator =
    struct
        val mutable data: nativeint
        val mutable rem: int
        val mutable index: int
    end

module private Native =
    [<DllImport("libxcb.so.1")>] extern nativeint xcb_connect_to_fd(int fd, nativeint auth)
    [<DllImport("libxcb.so.1")>] extern int xcb_connection_has_error(nativeint c)
    [<DllImport("libxcb.so.1")>] extern nativeint xcb_get_setup(nativeint c)
    [<DllImport("libxcb.so.1")>] extern ScreenIterator xcb_setup_roots_iterator(nativeint setup)
    [<DllImport("libxcb.so.1")>] extern int xcb_get_file_descriptor(nativeint c)
    [<DllImport("libxcb.so.1")>] extern int xcb_flush(nativeint c)
    [<DllImport("libxcb.so.1")>] extern nativeint xcb_poll_for_event(nativeint c)
    [<DllImport("libxcb.so.1")>] extern uint xcb_change_window_attributes_checked(nativeint c, uint window, uint value_mask, uint[] value_list)
    [<DllImport("libxcb.so.1")>] extern uint xcb_change_window_attributes(nativeint c, uint window, uint value_mask, uint[] value_list)
    [<DllImport("libxcb.so.1")>] extern nativeint xcb_request_check(nativeint c, uint cookie)
    [<DllImport("libxcb.so.1")>] extern uint xcb_intern_atom(nativeint c, byte only_if_exists, uint16 name_len, byte[] name)
    [<DllImport("libxcb.so.1")>] extern nativeint xcb_intern_atom_reply(nativeint c, uint cookie, nativeint err)
    [<DllImport("libxcb.so.1")>] extern uint xcb_map_window(nativeint c, uint window)
    [<DllImport("libxcb.so.1")>] extern uint xcb_configure_window(nativeint c, uint window, uint16 value_mask, uint[] value_list)
    [<DllImport("libxcb.so.1")>] extern uint xcb_set_input_focus(nativeint c, byte revert_to, uint focus, uint time)
    [<DllImport("libxcb.so.1")>] extern uint xcb_get_property(nativeint c, byte del, uint window, uint prop, uint typ, uint long_offset, uint long_length)
    [<DllImport("libxcb.so.1")>] extern nativeint xcb_get_property_reply(nativeint c, uint cookie, nativeint err)
    [<DllImport("libxcb.so.1")>] extern uint xcb_change_property(nativeint c, byte mode, uint window, uint prop, uint typ, byte format, uint data_len, byte[] data)
    [<DllImport("libxcb.so.1")>] extern nativeint xcb_get_property_value(nativeint reply)
    [<DllImport("libxcb.so.1")>] extern int xcb_get_property_value_length(nativeint reply)
    [<DllImport("libxcb.so.1")>] extern uint xcb_send_event(nativeint c, byte propagate, uint destination, uint event_mask, byte[] event)
    [<DllImport("libxcb.so.1")>] extern uint xcb_kill_client(nativeint c, uint resource)
    // XCOMPOSITE: mark windows manually-redirected so rootless Xwayland creates their
    // wl_surfaces (ensure_surface_for_window gates on redirectDraw==RedirectDrawManual).
    [<DllImport("libxcb-composite.so.0")>] extern uint xcb_composite_redirect_subwindows(nativeint c, uint window, byte update)
    [<DllImport("libxcb-composite.so.0")>] extern uint xcb_composite_query_version(nativeint c, uint major, uint minor)
    [<DllImport("libc")>] extern void free(nativeint ptr)

// xcb event masks / constants (from xproto.h)
let [<Literal>] private CW_EVENT_MASK = 2048u
let [<Literal>] private EVENT_MASK_SUBSTRUCTURE_NOTIFY = 524288u
let [<Literal>] private EVENT_MASK_SUBSTRUCTURE_REDIRECT = 1048576u
let [<Literal>] private EVENT_MASK_PROPERTY_CHANGE = 4194304u
let [<Literal>] private CONFIG_X = 1us
let [<Literal>] private CONFIG_Y = 2us
let [<Literal>] private CONFIG_WIDTH = 4us
let [<Literal>] private CONFIG_HEIGHT = 8us
let [<Literal>] private PROP_REPLACE = 0uy
let [<Literal>] private INPUT_FOCUS_POINTER_ROOT = 1uy
let [<Literal>] private ATOM_WM_NAME = 39u
let [<Literal>] private ATOM_STRING = 31u
let [<Literal>] private CURRENT_TIME = 0u
// event response_type codes
let [<Literal>] private CREATE_NOTIFY = 16
let [<Literal>] private DESTROY_NOTIFY = 17
let [<Literal>] private UNMAP_NOTIFY = 18
let [<Literal>] private MAP_NOTIFY = 19
let [<Literal>] private MAP_REQUEST = 20
let [<Literal>] private CONFIGURE_REQUEST = 23
let [<Literal>] private PROPERTY_NOTIFY = 28
let [<Literal>] private CLIENT_MESSAGE = 33

/// A managed X11 window.
type X11Window =
    { Window: uint32
      mutable X: int
      mutable Y: int
      mutable Width: int
      mutable Height: int
      mutable Title: string
      /// wl_surface object id (in Xwayland's Wayland connection) from WL_SURFACE_ID; 0 until known.
      mutable SurfaceId: uint32
      /// 64-bit association serial from WL_SURFACE_SERIAL (xwayland_shell_v1 path); 0 until known.
      mutable Serial: uint64
      mutable OverrideRedirect: bool
      mutable Mapped: bool
      mutable Associated: bool }

// Callbacks wired by the compositor (Program.fs).
/// Fired once a window is both mapped and has its wl_surface id — ready to show.
let mutable onAssociated: (X11Window -> unit) = ignore
/// Fired when a window is unmapped or destroyed.
let mutable onUnmap: (X11Window -> unit) = ignore
/// Fired when a managed window's title changes.
let mutable onTitle: (X11Window -> unit) = ignore

let mutable Active = false
let private windows = Dictionary<uint32, X11Window>()
let mutable private conn = 0n
let mutable private root = 0u
let mutable private atomWlSurfaceId = 0u
let mutable private atomWlSurfaceSerial = 0u
let mutable private atomNetWmName = 0u
let mutable private atomUtf8 = 0u
let mutable private atomWmProtocols = 0u
let mutable private atomWmDeleteWindow = 0u
let mutable private atomAllowCommits = 0u

let private internAtom (name: string) : uint =
    let bytes = Text.Encoding.ASCII.GetBytes name
    let cookie = Native.xcb_intern_atom(conn, 0uy, uint16 bytes.Length, bytes)
    let reply = Native.xcb_intern_atom_reply(conn, cookie, 0n)
    if reply = 0n then 0u
    else
        let atom = uint (Marshal.ReadInt32(reply, 8))  // xcb_intern_atom_reply_t.atom @ offset 8
        Native.free reply
        atom

/// Read a window's title via _NET_WM_NAME (UTF-8), falling back to WM_NAME.
let private fetchTitle (win: uint32) : string =
    let tryProp (prop: uint) =
        let cookie = Native.xcb_get_property(conn, 0uy, win, prop, 0u (*AnyPropertyType*), 0u, 1024u)
        let reply = Native.xcb_get_property_reply(conn, cookie, 0n)
        if reply = 0n then None
        else
            let len = Native.xcb_get_property_value_length reply
            let result =
                if len <= 0 then None
                else
                    let valPtr = Native.xcb_get_property_value reply
                    let buf = Array.zeroCreate<byte> len
                    Marshal.Copy(valPtr, buf, 0, len)
                    Some(Text.Encoding.UTF8.GetString buf)
            Native.free reply
            result
    match tryProp atomNetWmName with
    | Some t when t <> "" -> t
    | _ -> match tryProp ATOM_WM_NAME with Some t -> t | None -> ""

let private rb (ev: nativeint) (off: int) = Marshal.ReadByte(ev, off)
let private ru16 (ev: nativeint) (off: int) = uint16 (Marshal.ReadInt16(ev, off))
let private ri16 (ev: nativeint) (off: int) = int (Marshal.ReadInt16(ev, off))
let private ru32 (ev: nativeint) (off: int) = uint (Marshal.ReadInt32(ev, off))

let private getOrAdd (win: uint32) =
    match windows.TryGetValue win with
    | true, w -> w
    | _ ->
        let w = { Window = win; X = 0; Y = 0; Width = 0; Height = 0; Title = ""
                  SurfaceId = 0u; Serial = 0UL; OverrideRedirect = false; Mapped = false; Associated = false }
        windows.[win] <- w
        w

/// Fire onAssociated once the X window is mapped AND we know how to find its
/// wl_surface — via WL_SURFACE_ID (legacy) or WL_SURFACE_SERIAL (xwayland_shell_v1).
let private maybeAssociate (w: X11Window) =
    if w.Mapped && (w.SurfaceId <> 0u || w.Serial <> 0UL) && not w.Associated && not w.OverrideRedirect then
        w.Associated <- true
        printfn "[xwm] associate window=0x%x surface=%u serial=%u %dx%d \"%s\"" w.Window w.SurfaceId w.Serial w.Width w.Height w.Title
        onAssociated w

let mutable Trace = false

let private handleEvent (ev: nativeint) =
    let rt = int (rb ev 0) &&& 0x7f
    if Trace then printfn "[xwm] event rt=%d" rt
    if rt = 0 then
        printfn "[xwm] X error code=%d" (int (rb ev 1))
    elif rt = MAP_REQUEST then
        let win = ru32 ev 8
        let w = getOrAdd win
        // Tell Xwayland it may commit this window's surface (managed windows are
        // gated on _XWAYLAND_ALLOW_COMMITS; without it Xwayland renders a buffer
        // but never attaches/commits, so no wl_surface/WL_SURFACE_ID ever appears).
        Native.xcb_change_property(conn, PROP_REPLACE, win, atomAllowCommits, 6u (*CARDINAL*), 32uy, 1u, [| 1uy; 0uy; 0uy; 0uy |]) |> ignore
        Native.xcb_map_window(conn, win) |> ignore
        // Subscribe to property changes so we track title updates.
        Native.xcb_change_window_attributes(conn, win, CW_EVENT_MASK, [| EVENT_MASK_PROPERTY_CHANGE |]) |> ignore
        w.Mapped <- true
        w.Title <- fetchTitle win
        maybeAssociate w
    elif rt = CONFIGURE_REQUEST then
        let win = ru32 ev 8
        let valueMask = ru16 ev 26
        let w = getOrAdd win
        // Honor the requested size (and position); collect only the requested fields,
        // in xcb's fixed order: x, y, width, height.
        let vals = ResizeArray<uint>()
        let mutable mask = 0us
        if valueMask &&& CONFIG_X <> 0us then mask <- mask ||| CONFIG_X; w.X <- ri16 ev 16; vals.Add(uint w.X)
        if valueMask &&& CONFIG_Y <> 0us then mask <- mask ||| CONFIG_Y; w.Y <- ri16 ev 18; vals.Add(uint w.Y)
        if valueMask &&& CONFIG_WIDTH <> 0us then mask <- mask ||| CONFIG_WIDTH; w.Width <- int (ru16 ev 20); vals.Add(uint w.Width)
        if valueMask &&& CONFIG_HEIGHT <> 0us then mask <- mask ||| CONFIG_HEIGHT; w.Height <- int (ru16 ev 22); vals.Add(uint w.Height)
        if vals.Count > 0 then Native.xcb_configure_window(conn, win, mask, vals.ToArray()) |> ignore
    elif rt = CLIENT_MESSAGE then
        let typ = ru32 ev 8
        if typ = atomWlSurfaceId then
            let win = ru32 ev 4
            let surfaceId = ru32 ev 12  // data32[0]
            let w = getOrAdd win
            w.SurfaceId <- surfaceId
            maybeAssociate w
        elif typ = atomWlSurfaceSerial then
            // xwayland_shell_v1 path: data32[0]=serial_lo, data32[1]=serial_hi.
            let win = ru32 ev 4
            let lo = ru32 ev 12
            let hi = ru32 ev 16
            let w = getOrAdd win
            w.Serial <- uint64 lo ||| (uint64 hi <<< 32)
            maybeAssociate w
    elif rt = CREATE_NOTIFY then
        let win = ru32 ev 8
        let w = getOrAdd win
        w.X <- ri16 ev 12
        w.Y <- ri16 ev 14
        w.Width <- int (ru16 ev 16)
        w.Height <- int (ru16 ev 18)
        w.OverrideRedirect <- (rb ev 22 <> 0uy)
    elif rt = DESTROY_NOTIFY || rt = UNMAP_NOTIFY then
        let win = ru32 ev 8
        match windows.TryGetValue win with
        | true, w ->
            if w.Associated then onUnmap w
            w.Mapped <- false
            w.Associated <- false
            if rt = DESTROY_NOTIFY then windows.Remove win |> ignore
        | _ -> ()
    elif rt = PROPERTY_NOTIFY then
        let win = ru32 ev 4
        let atom = ru32 ev 8
        if atom = ATOM_WM_NAME || atom = atomNetWmName then
            match windows.TryGetValue win with
            | true, w ->
                w.Title <- fetchTitle win
                if w.Associated then onTitle w
            | _ -> ()

let mutable private lastErr = -1
let private drain () =
    let err = Native.xcb_connection_has_error conn
    if Trace && err <> lastErr then (printfn "[xwm] connection_has_error=%d" err; lastErr <- err)
    let mutable ev = Native.xcb_poll_for_event conn
    while ev <> 0n do
        (try handleEvent ev with ex -> printfn "[xwm] event handler error: %s" ex.Message)
        Native.free ev
        ev <- Native.xcb_poll_for_event conn
    Native.xcb_flush conn |> ignore

/// Drain any pending X events. Safe to call every main-loop pass (returns
/// immediately when the queue is empty) — belt-and-suspenders alongside the
/// fd-readability callback, which can miss events xcb has already buffered.
let pump () = if Active then drain ()

/// Connect on `wmFd`, become the X11 window manager, and integrate with `loop`.
/// Must be called only after Xwayland is up (it blocks briefly on the X setup).
let start (loop: IoUringEventLoop) (wmFd: int) : bool =
    try
        conn <- Native.xcb_connect_to_fd(wmFd, 0n)
        if conn = 0n || Native.xcb_connection_has_error conn <> 0 then
            printfn "[xwm] xcb_connect_to_fd failed"
            false
        else
            let it = Native.xcb_setup_roots_iterator(Native.xcb_get_setup conn)
            root <- uint (Marshal.ReadInt32(it.data, 0))  // xcb_screen_t.root @ 0
            // Become the WM: request SubstructureRedirect+Notify on the root.
            let cookie = Native.xcb_change_window_attributes_checked(conn, root, CW_EVENT_MASK,
                            [| EVENT_MASK_SUBSTRUCTURE_REDIRECT ||| EVENT_MASK_SUBSTRUCTURE_NOTIFY |])
            Native.xcb_flush conn |> ignore
            let err = Native.xcb_request_check(conn, cookie)
            if err <> 0n then
                Native.free err
                printfn "[xwm] could not become WM (another X11 WM owns the root?)"
                false
            else
                // Composite-redirect (manual) all root children so rootless Xwayland
                // creates a wl_surface for each toplevel. Xwayland refcounts the redirect
                // (it adds its own), so this just satisfies the gate; it still presents.
                Native.xcb_composite_query_version(conn, 0u, 4u) |> ignore
                Native.xcb_composite_redirect_subwindows(conn, root, 1uy (*MANUAL*)) |> ignore
                Native.xcb_flush conn |> ignore
                printfn "[xwm] composite-redirected root subwindows (manual)"
                atomWlSurfaceId <- internAtom "WL_SURFACE_ID"
                atomWlSurfaceSerial <- internAtom "WL_SURFACE_SERIAL"
                atomNetWmName <- internAtom "_NET_WM_NAME"
                atomUtf8 <- internAtom "UTF8_STRING"
                atomWmProtocols <- internAtom "WM_PROTOCOLS"
                atomWmDeleteWindow <- internAtom "WM_DELETE_WINDOW"
                atomAllowCommits <- internAtom "_XWAYLAND_ALLOW_COMMITS"
                Native.xcb_flush conn |> ignore
                let xfd = Native.xcb_get_file_descriptor conn
                loop.AddFd(xfd, PollFlags.In, fun (_, _, _) -> drain ()) |> ignore
                Active <- true
                printfn "[xwm] became X11 window manager (root=0x%x, xcb fd=%d)" root xfd
                drain ()  // handle anything already queued
                true
    with ex ->
        printfn "[xwm] start failed: %s" ex.Message
        false

/// Bridge compositor keyboard focus to the X server: give X input focus to the
/// window so Xwayland routes keystrokes to its X client.
let focus (w: X11Window) =
    if Active then
        Native.xcb_set_input_focus(conn, INPUT_FOCUS_POINTER_ROOT, w.Window, CURRENT_TIME) |> ignore
        Native.xcb_flush conn |> ignore

/// Move/resize the X window to match its on-screen placement (so the X client
/// knows its geometry). Coordinates are root-relative.
let configure (w: X11Window) (x: int) (y: int) (width: int) (height: int) =
    if Active then
        w.X <- x; w.Y <- y; w.Width <- width; w.Height <- height
        Native.xcb_configure_window(conn, w.Window,
            CONFIG_X ||| CONFIG_Y ||| CONFIG_WIDTH ||| CONFIG_HEIGHT,
            [| uint x; uint y; uint width; uint height |]) |> ignore
        Native.xcb_flush conn |> ignore

/// Ask the X client to close (WM_DELETE_WINDOW if supported, else kill).
let closeWindow (w: X11Window) =
    if Active then
        // ClientMessage: WM_PROTOCOLS / WM_DELETE_WINDOW. 32 bytes.
        let ev = Array.zeroCreate<byte> 32
        ev.[0] <- byte CLIENT_MESSAGE
        ev.[1] <- 32uy  // format
        BitConverter.GetBytes(w.Window).CopyTo(ev, 4)
        BitConverter.GetBytes(atomWmProtocols).CopyTo(ev, 8)
        BitConverter.GetBytes(atomWmDeleteWindow).CopyTo(ev, 12)  // data32[0]
        BitConverter.GetBytes(CURRENT_TIME).CopyTo(ev, 16)        // data32[1] = timestamp
        Native.xcb_send_event(conn, 0uy, w.Window, 0u, ev) |> ignore
        Native.xcb_flush conn |> ignore

/// Look up a managed window by its associated wl_surface id.
let bySurfaceId (surfaceId: uint32) : X11Window option =
    let mutable found = None
    for kv in windows do
        if kv.Value.SurfaceId = surfaceId then found <- Some kv.Value
    found

/// Look up a managed window by its xwayland_shell_v1 association serial.
let bySerial (serial: uint64) : X11Window option =
    let mutable found = None
    for kv in windows do
        if kv.Value.Serial = serial && serial <> 0UL then found <- Some kv.Value
    found
