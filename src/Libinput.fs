/// Libinput - Input device handling
///
/// Provides access to keyboard, mouse, and other input devices via libinput.
/// Follows wlroots' approach but simplified for F#.
module Composit.Libinput

open System
open System.Runtime.InteropServices
open FSharp.NativeInterop

#nowarn "9"

// ============================================================================
// Libinput Types and Constants
// ============================================================================

/// Device capabilities
[<Flags>]
type DeviceCap =
    | Keyboard = 0
    | Pointer = 1
    | Touch = 2
    | TabletTool = 3
    | TabletPad = 4
    | Gesture = 5
    | Switch = 6

/// Event types
type EventType =
    | None = 0
    | DeviceAdded = 1
    | DeviceRemoved = 2
    | KeyboardKey = 300
    | PointerMotion = 400
    | PointerMotionAbsolute = 401
    | PointerButton = 402
    | PointerAxis = 403
    | PointerScrollWheel = 404
    | PointerScrollFinger = 405
    | PointerScrollContinuous = 406
    | TouchDown = 500
    | TouchUp = 501
    | TouchMotion = 502
    | TouchCancel = 503
    | TouchFrame = 504

/// Key state
type KeyState =
    | Released = 0
    | Pressed = 1

/// Button state
type ButtonState =
    | Released = 0
    | Pressed = 1

/// Pointer axis
type PointerAxis =
    | Vertical = 0
    | Horizontal = 1

// ============================================================================
// Libinput Interface (for device open/close)
// ============================================================================

/// Function pointers for libinput_interface
[<Struct; StructLayout(LayoutKind.Sequential)>]
type LibinputInterface =
    val mutable open_restricted: nativeint   // int (*)(const char *path, int flags, void *user_data)
    val mutable close_restricted: nativeint  // void (*)(int fd, void *user_data)

// ============================================================================
// Native Bindings
// ============================================================================

module Native =
    // libinput holds onto the interface pointer for the context's lifetime, so it
    // must point at memory that outlives the call (NOT a byref to a local struct).
    [<DllImport("libinput.so.10", EntryPoint = "libinput_udev_create_context")>]
    extern nativeint libinput_udev_create_context(nativeint iface, nativeint userData, nativeint udev)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_path_create_context")>]
    extern nativeint libinput_path_create_context(nativeint iface, nativeint userData)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_path_add_device")>]
    extern nativeint libinput_path_add_device(nativeint ctx, string path)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_path_remove_device")>]
    extern void libinput_path_remove_device(nativeint device)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_udev_assign_seat")>]
    extern int libinput_udev_assign_seat(nativeint ctx, string seatId)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_get_fd")>]
    extern int libinput_get_fd(nativeint ctx)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_dispatch")>]
    extern int libinput_dispatch(nativeint ctx)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_get_event")>]
    extern nativeint libinput_get_event(nativeint ctx)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_destroy")>]
    extern void libinput_event_destroy(nativeint event)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_get_type")>]
    extern EventType libinput_event_get_type(nativeint event)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_get_device")>]
    extern nativeint libinput_event_get_device(nativeint event)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_unref")>]
    extern nativeint libinput_unref(nativeint ctx)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_suspend")>]
    extern void libinput_suspend(nativeint ctx)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_resume")>]
    extern int libinput_resume(nativeint ctx)

    // Device functions
    [<DllImport("libinput.so.10", EntryPoint = "libinput_device_get_name")>]
    extern nativeint libinput_device_get_name(nativeint device)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_device_has_capability")>]
    extern int libinput_device_has_capability(nativeint device, DeviceCap cap)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_device_ref")>]
    extern nativeint libinput_device_ref(nativeint device)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_device_unref")>]
    extern nativeint libinput_device_unref(nativeint device)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_device_set_user_data")>]
    extern void libinput_device_set_user_data(nativeint device, nativeint data)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_device_get_user_data")>]
    extern nativeint libinput_device_get_user_data(nativeint device)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_device_led_update")>]
    extern void libinput_device_led_update(nativeint device, uint32 leds)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_device_config_tap_get_finger_count")>]
    extern int libinput_device_config_tap_get_finger_count(nativeint device)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_device_config_tap_set_enabled")>]
    extern int libinput_device_config_tap_set_enabled(nativeint device, int enabled)

    // Keyboard events
    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_get_keyboard_event")>]
    extern nativeint libinput_event_get_keyboard_event(nativeint event)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_keyboard_get_time_usec")>]
    extern uint64 libinput_event_keyboard_get_time_usec(nativeint kbEvent)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_keyboard_get_key")>]
    extern uint32 libinput_event_keyboard_get_key(nativeint kbEvent)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_keyboard_get_key_state")>]
    extern KeyState libinput_event_keyboard_get_key_state(nativeint kbEvent)

    // Pointer events
    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_get_pointer_event")>]
    extern nativeint libinput_event_get_pointer_event(nativeint event)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_get_time_usec")>]
    extern uint64 libinput_event_pointer_get_time_usec(nativeint ptrEvent)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_get_dx")>]
    extern double libinput_event_pointer_get_dx(nativeint ptrEvent)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_get_dy")>]
    extern double libinput_event_pointer_get_dy(nativeint ptrEvent)

    // Absolute pointer motion (tablets, touchscreens, VM SPICE/virtio tablet),
    // mapped into [0,width]/[0,height] pixels.
    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_get_absolute_x_transformed")>]
    extern double libinput_event_pointer_get_absolute_x_transformed(nativeint ptrEvent, uint32 width)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_get_absolute_y_transformed")>]
    extern double libinput_event_pointer_get_absolute_y_transformed(nativeint ptrEvent, uint32 height)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_get_button")>]
    extern uint32 libinput_event_pointer_get_button(nativeint ptrEvent)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_get_button_state")>]
    extern ButtonState libinput_event_pointer_get_button_state(nativeint ptrEvent)

    // Scroll/axis functions
    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_has_axis")>]
    extern int libinput_event_pointer_has_axis(nativeint ptrEvent, PointerAxis axis)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_get_scroll_value")>]
    extern double libinput_event_pointer_get_scroll_value(nativeint ptrEvent, PointerAxis axis)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_pointer_get_scroll_value_v120")>]
    extern double libinput_event_pointer_get_scroll_value_v120(nativeint ptrEvent, PointerAxis axis)

    // Touch events
    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_get_touch_event")>]
    extern nativeint libinput_event_get_touch_event(nativeint event)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_touch_get_time_usec")>]
    extern uint64 libinput_event_touch_get_time_usec(nativeint touchEvent)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_touch_get_slot")>]
    extern int libinput_event_touch_get_slot(nativeint touchEvent)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_touch_get_x_transformed")>]
    extern double libinput_event_touch_get_x_transformed(nativeint touchEvent, uint32 width)

    [<DllImport("libinput.so.10", EntryPoint = "libinput_event_touch_get_y_transformed")>]
    extern double libinput_event_touch_get_y_transformed(nativeint touchEvent, uint32 height)

    // libudev for udev context
    [<DllImport("libudev.so.1", EntryPoint = "udev_new")>]
    extern nativeint udev_new()

    [<DllImport("libudev.so.1", EntryPoint = "udev_unref")>]
    extern nativeint udev_unref(nativeint udev)

    // libc for open/close
    [<DllImport("libc", EntryPoint = "open")>]
    extern int libc_open(string path, int flags)

    [<DllImport("libc", EntryPoint = "close")>]
    extern int libc_close(int fd)

    let O_RDONLY = 0
    let O_WRONLY = 1
    let O_RDWR = 2
    let O_CLOEXEC = 0x80000

// ============================================================================
// Managed Types
// ============================================================================

/// Keyboard key event
type KeyboardKeyEvent = {
    TimeMs: uint32
    Keycode: uint32
    State: KeyState
}

/// Pointer motion event
type PointerMotionEvent = {
    TimeMs: uint32
    Dx: float
    Dy: float
}

/// Absolute pointer motion (tablet/touchscreen/VM tablet): the new cursor
/// position in screen pixels, already transformed by the output size.
type PointerMotionAbsoluteEvent = {
    TimeMs: uint32
    X: float
    Y: float
}

/// Pointer button event
type PointerButtonEvent = {
    TimeMs: uint32
    Button: uint32
    State: ButtonState
}

/// Pointer scroll/axis event
type PointerScrollEvent = {
    TimeMs: uint32
    Vertical: float option
    Horizontal: float option
    /// Discrete scroll steps (for wheel mice) - v120 units (120 = 1 notch)
    VerticalDiscrete: float option
    HorizontalDiscrete: float option
}

/// Touch event data
type TouchDownEvent = {
    TimeMs: uint32
    Slot: int
    X: float  // Surface coordinates
    Y: float
}

type TouchUpEvent = {
    TimeMs: uint32
    Slot: int
}

type TouchMotionEvent = {
    TimeMs: uint32
    Slot: int
    X: float
    Y: float
}

/// Input event (discriminated union)
type InputEvent =
    | DeviceAdded of deviceName: string * hasKeyboard: bool * hasPointer: bool
    | DeviceRemoved of deviceName: string
    | KeyboardKey of KeyboardKeyEvent
    | PointerMotion of PointerMotionEvent
    | PointerMotionAbsolute of PointerMotionAbsoluteEvent
    | PointerButton of PointerButtonEvent
    | PointerScroll of PointerScrollEvent
    | TouchDown of TouchDownEvent
    | TouchUp of TouchUpEvent
    | TouchMotion of TouchMotionEvent
    | TouchFrame
    | TouchCancel

/// Output size, used to transform absolute pointer events (tablet/touch) into
/// screen pixels. Set by the compositor once the backend output is known.
let mutable screenW = 1920
let mutable screenH = 1080

/// Input device wrapper
type InputDevice = {
    Handle: nativeint
    Name: string
    HasKeyboard: bool
    HasPointer: bool
}

// ============================================================================
// Libinput Context
// ============================================================================

/// Callback delegates for libinput interface
type OpenRestrictedDelegate = delegate of string * int * nativeint -> int
type CloseRestrictedDelegate = delegate of int * nativeint -> unit

/// Device open/close hooks, installed by the compositor when a logind session owns
/// the seat (see Composit.Logind). With them, libinput never touches /dev/input
/// itself: logind opens the nodes, revokes them on a VT switch and hands fresh ones
/// back afterwards. `openHook` returns a negative fd to mean "not mine, open it the
/// normal way"; `closeHook` returns true when it has taken care of the fd.
let mutable openHook: (string -> int) option = None
let mutable closeHook: (int -> bool) option = None

/// Libinput context for reading input events
type LibinputContext private (ctx: nativeint, udev: nativeint, openDel: OpenRestrictedDelegate, closeDel: CloseRestrictedDelegate) =
    let mutable disposed = false
    let devices = System.Collections.Generic.Dictionary<nativeint, InputDevice>()

    // Static open/close callbacks (must be kept alive)
    static let mutable staticOpenCallback: OpenRestrictedDelegate = null
    static let mutable staticCloseCallback: CloseRestrictedDelegate = null
    // Unmanaged libinput_interface struct; libinput dereferences it for the whole
    // context lifetime (including device close during libinput_unref), so it is
    // allocated once and never freed.
    static let mutable staticIfacePtr: nativeint = 0n

    static let openRestricted (path: string) (flags: int) (userData: nativeint) : int =
        match openHook with
        | Some take ->
            let fd = take path
            if fd >= 0 then fd else Native.libc_open(path, flags ||| Native.O_CLOEXEC)
        | None -> Native.libc_open(path, flags ||| Native.O_CLOEXEC)

    static let closeRestricted (fd: int) (userData: nativeint) : unit =
        match closeHook with
        | Some release when release fd -> ()
        | _ -> Native.libc_close(fd) |> ignore

    static member private EnsureIface() : nativeint =
        if staticIfacePtr = 0n then
            staticOpenCallback <- OpenRestrictedDelegate(openRestricted)
            staticCloseCallback <- CloseRestrictedDelegate(closeRestricted)
            let p = Marshal.AllocHGlobal(2 * IntPtr.Size)
            Marshal.WriteIntPtr(p, 0, Marshal.GetFunctionPointerForDelegate(staticOpenCallback))
            Marshal.WriteIntPtr(p, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(staticCloseCallback))
            staticIfacePtr <- p
        staticIfacePtr

    /// Create libinput context using udev (auto-detects devices)
    static member CreateUdev(seatName: string) =
        try
            let udev = Native.udev_new()
            if udev = 0n then
                None
            else
                let ctx = Native.libinput_udev_create_context(LibinputContext.EnsureIface(), 0n, udev)
                if ctx = 0n then
                    Native.udev_unref(udev) |> ignore
                    None
                else
                    let ret = Native.libinput_udev_assign_seat(ctx, seatName)
                    if ret < 0 then
                        Native.libinput_unref(ctx) |> ignore
                        Native.udev_unref(udev) |> ignore
                        None
                    else
                        Some (new LibinputContext(ctx, udev, staticOpenCallback, staticCloseCallback))
        with
        | :? System.DllNotFoundException -> None
        | :? System.EntryPointNotFoundException -> None

    /// Create libinput context using path (manual device specification)
    static member CreatePath() =
        let ctx = Native.libinput_path_create_context(LibinputContext.EnsureIface(), 0n)
        if ctx = 0n then
            None
        else
            Some (new LibinputContext(ctx, 0n, staticOpenCallback, staticCloseCallback))

    /// Add a device by path (for path-based context)
    member _.AddDevice(path: string) =
        let dev = Native.libinput_path_add_device(ctx, path)
        dev <> 0n

    /// Get the file descriptor for event loop integration
    member _.Fd = Native.libinput_get_fd(ctx)

    /// Number of devices seen so far (populated as DeviceAdded events are drained)
    member _.DeviceCount = devices.Count

    /// Dispatch pending events (call after fd is readable)
    member _.Dispatch() =
        Native.libinput_dispatch(ctx) |> ignore


    /// Get next event (returns None when no more events)
    member this.GetEvent() : InputEvent option =
        let eventPtr = Native.libinput_get_event(ctx)
        if eventPtr = 0n then
            None
        else
            try
                let eventType = Native.libinput_event_get_type(eventPtr)
                match eventType with
                | EventType.DeviceAdded ->
                    let devPtr = Native.libinput_event_get_device(eventPtr)
                    let namePtr = Native.libinput_device_get_name(devPtr)
                    let name = if namePtr = 0n then "unknown" else Marshal.PtrToStringAnsi(namePtr)
                    let hasKb = Native.libinput_device_has_capability(devPtr, DeviceCap.Keyboard) <> 0
                    let hasPtr = Native.libinput_device_has_capability(devPtr, DeviceCap.Pointer) <> 0

                    let dev = {
                        Handle = devPtr
                        Name = name
                        HasKeyboard = hasKb
                        HasPointer = hasPtr
                    }
                    devices.[devPtr] <- dev
                    Native.libinput_device_ref(devPtr) |> ignore

                    // Touchpads default to tap-to-click off; turn it on
                    if Native.libinput_device_config_tap_get_finger_count(devPtr) > 0 then
                        Native.libinput_device_config_tap_set_enabled(devPtr, 1) |> ignore

                    Some (DeviceAdded(name, hasKb, hasPtr))

                | EventType.DeviceRemoved ->
                    let devPtr = Native.libinput_event_get_device(eventPtr)
                    let name =
                        match devices.TryGetValue(devPtr) with
                        | true, dev ->
                            devices.Remove(devPtr) |> ignore
                            Native.libinput_device_unref(devPtr) |> ignore
                            dev.Name
                        | false, _ -> "unknown"
                    Some (DeviceRemoved name)

                | EventType.KeyboardKey ->
                    let kbEvent = Native.libinput_event_get_keyboard_event(eventPtr)
                    let timeUs = Native.libinput_event_keyboard_get_time_usec(kbEvent)
                    let key = Native.libinput_event_keyboard_get_key(kbEvent)
                    let state = Native.libinput_event_keyboard_get_key_state(kbEvent)
                    Some (KeyboardKey {
                        TimeMs = uint32 (timeUs / 1000UL)
                        Keycode = key
                        State = state
                    })

                | EventType.PointerMotion ->
                    let ptrEvent = Native.libinput_event_get_pointer_event(eventPtr)
                    let timeUs = Native.libinput_event_pointer_get_time_usec(ptrEvent)
                    let dx = Native.libinput_event_pointer_get_dx(ptrEvent)
                    let dy = Native.libinput_event_pointer_get_dy(ptrEvent)
                    Some (PointerMotion {
                        TimeMs = uint32 (timeUs / 1000UL)
                        Dx = dx
                        Dy = dy
                    })

                | EventType.PointerMotionAbsolute ->
                    // Tablet / touchscreen / VM SPICE tablet: absolute position.
                    let ptrEvent = Native.libinput_event_get_pointer_event(eventPtr)
                    let timeUs = Native.libinput_event_pointer_get_time_usec(ptrEvent)
                    let x = Native.libinput_event_pointer_get_absolute_x_transformed(ptrEvent, uint32 screenW)
                    let y = Native.libinput_event_pointer_get_absolute_y_transformed(ptrEvent, uint32 screenH)
                    Some (PointerMotionAbsolute {
                        TimeMs = uint32 (timeUs / 1000UL)
                        X = x
                        Y = y
                    })

                | EventType.PointerButton ->
                    let ptrEvent = Native.libinput_event_get_pointer_event(eventPtr)
                    let timeUs = Native.libinput_event_pointer_get_time_usec(ptrEvent)
                    let btn = Native.libinput_event_pointer_get_button(ptrEvent)
                    let state = Native.libinput_event_pointer_get_button_state(ptrEvent)
                    Some (PointerButton {
                        TimeMs = uint32 (timeUs / 1000UL)
                        Button = btn
                        State = state
                    })

                | EventType.PointerScrollWheel
                | EventType.PointerScrollFinger
                | EventType.PointerScrollContinuous
                | EventType.PointerAxis ->
                    let ptrEvent = Native.libinput_event_get_pointer_event(eventPtr)
                    let timeUs = Native.libinput_event_pointer_get_time_usec(ptrEvent)

                    let vertical =
                        if Native.libinput_event_pointer_has_axis(ptrEvent, PointerAxis.Vertical) <> 0 then
                            Some (Native.libinput_event_pointer_get_scroll_value(ptrEvent, PointerAxis.Vertical))
                        else None

                    let horizontal =
                        if Native.libinput_event_pointer_has_axis(ptrEvent, PointerAxis.Horizontal) <> 0 then
                            Some (Native.libinput_event_pointer_get_scroll_value(ptrEvent, PointerAxis.Horizontal))
                        else None

                    // v120 discrete values (for wheel mice)
                    let verticalDiscrete =
                        if eventType = EventType.PointerScrollWheel &&
                           Native.libinput_event_pointer_has_axis(ptrEvent, PointerAxis.Vertical) <> 0 then
                            Some (Native.libinput_event_pointer_get_scroll_value_v120(ptrEvent, PointerAxis.Vertical))
                        else None

                    let horizontalDiscrete =
                        if eventType = EventType.PointerScrollWheel &&
                           Native.libinput_event_pointer_has_axis(ptrEvent, PointerAxis.Horizontal) <> 0 then
                            Some (Native.libinput_event_pointer_get_scroll_value_v120(ptrEvent, PointerAxis.Horizontal))
                        else None

                    Some (PointerScroll {
                        TimeMs = uint32 (timeUs / 1000UL)
                        Vertical = vertical
                        Horizontal = horizontal
                        VerticalDiscrete = verticalDiscrete
                        HorizontalDiscrete = horizontalDiscrete
                    })

                | EventType.TouchDown ->
                    let touchEvent = Native.libinput_event_get_touch_event(eventPtr)
                    let timeUs = Native.libinput_event_touch_get_time_usec(touchEvent)
                    let slot = Native.libinput_event_touch_get_slot(touchEvent)
                    // Get coordinates transformed to 1920x1080 (standard HD)
                    let x = Native.libinput_event_touch_get_x_transformed(touchEvent, 1920u)
                    let y = Native.libinput_event_touch_get_y_transformed(touchEvent, 1080u)
                    Some (TouchDown {
                        TimeMs = uint32 (timeUs / 1000UL)
                        Slot = slot
                        X = x
                        Y = y
                    })

                | EventType.TouchUp ->
                    let touchEvent = Native.libinput_event_get_touch_event(eventPtr)
                    let timeUs = Native.libinput_event_touch_get_time_usec(touchEvent)
                    let slot = Native.libinput_event_touch_get_slot(touchEvent)
                    Some (TouchUp {
                        TimeMs = uint32 (timeUs / 1000UL)
                        Slot = slot
                    })

                | EventType.TouchMotion ->
                    let touchEvent = Native.libinput_event_get_touch_event(eventPtr)
                    let timeUs = Native.libinput_event_touch_get_time_usec(touchEvent)
                    let slot = Native.libinput_event_touch_get_slot(touchEvent)
                    let x = Native.libinput_event_touch_get_x_transformed(touchEvent, 1920u)
                    let y = Native.libinput_event_touch_get_y_transformed(touchEvent, 1080u)
                    Some (TouchMotion {
                        TimeMs = uint32 (timeUs / 1000UL)
                        Slot = slot
                        X = x
                        Y = y
                    })

                | EventType.TouchFrame ->
                    Some TouchFrame

                | EventType.TouchCancel ->
                    Some TouchCancel

                | _ ->
                    None  // Ignore other events for now
            finally
                Native.libinput_event_destroy(eventPtr)

    /// Process all pending events
    member this.ProcessEvents(handler: InputEvent -> unit) =
        this.Dispatch()
        let rec loop () =
            match this.GetEvent() with
            | Some evt ->
                handler evt
                loop ()
            | None -> ()
        loop ()

    /// Suspend input processing (for a VT switch): closes every device through
    /// close_restricted. logind has revoked those evdev fds anyway.
    member _.Suspend() =
        Native.libinput_suspend(ctx)

    /// Resume input processing (after a VT switch): re-opens the seat's devices
    /// through open_restricted, which on the logind path is served from the fds
    /// logind pushed us in ResumeDevice - no round trip.
    member _.Resume() =
        Native.libinput_resume(ctx) |> ignore

    member _.Dispose() =
        if not disposed then
            disposed <- true
            for kvp in devices do
                Native.libinput_device_unref(kvp.Key) |> ignore
            devices.Clear()
            Native.libinput_unref(ctx) |> ignore
            if udev <> 0n then
                Native.udev_unref(udev) |> ignore

    interface IDisposable with
        member this.Dispose() = this.Dispose()
