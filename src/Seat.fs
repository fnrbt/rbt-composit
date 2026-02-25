/// Seat - Input device management for Wayland
///
/// Implements wl_seat, wl_keyboard, wl_pointer protocols
module Composit.Seat

open System
open System.Text
open Composit.Libinput

// ============================================================================
// XKB Keymap (minimal - just enough for US keyboard)
// ============================================================================

/// XKB keymap for US keyboard with full navigation/function keys
let defaultKeymap = """xkb_keymap {
    xkb_keycodes "evdev" {
        minimum = 8;
        maximum = 255;
        <ESC> = 9;
        <AE01> = 10; <AE02> = 11; <AE03> = 12; <AE04> = 13; <AE05> = 14;
        <AE06> = 15; <AE07> = 16; <AE08> = 17; <AE09> = 18; <AE10> = 19;
        <AE11> = 20; <AE12> = 21; <BKSP> = 22;
        <TAB> = 23;
        <AD01> = 24; <AD02> = 25; <AD03> = 26; <AD04> = 27; <AD05> = 28;
        <AD06> = 29; <AD07> = 30; <AD08> = 31; <AD09> = 32; <AD10> = 33;
        <AD11> = 34; <AD12> = 35; <RTRN> = 36;
        <LCTL> = 37;
        <AC01> = 38; <AC02> = 39; <AC03> = 40; <AC04> = 41; <AC05> = 42;
        <AC06> = 43; <AC07> = 44; <AC08> = 45; <AC09> = 46; <AC10> = 47;
        <AC11> = 48; <TLDE> = 49;
        <LFSH> = 50; <BKSL> = 51;
        <AB01> = 52; <AB02> = 53; <AB03> = 54; <AB04> = 55; <AB05> = 56;
        <AB06> = 57; <AB07> = 58; <AB08> = 59; <AB09> = 60; <AB10> = 61;
        <RTSH> = 62;
        <KPMU> = 63; <LALT> = 64; <SPCE> = 65; <CAPS> = 66;
        <FK01> = 67; <FK02> = 68; <FK03> = 69; <FK04> = 70; <FK05> = 71;
        <FK06> = 72; <FK07> = 73; <FK08> = 74; <FK09> = 75; <FK10> = 76;
        <NMLK> = 77; <SCLK> = 78;
        <KP7> = 79; <KP8> = 80; <KP9> = 81; <KPSU> = 82;
        <KP4> = 83; <KP5> = 84; <KP6> = 85; <KPAD> = 86;
        <KP1> = 87; <KP2> = 88; <KP3> = 89; <KP0> = 90;
        <KPDL> = 91;
        <FK11> = 95; <FK12> = 96;
        <KPEN> = 104; <RCTL> = 105; <KPDV> = 106;
        <RALT> = 108;
        <HOME> = 110; <UP> = 111; <PGUP> = 112;
        <LEFT> = 113; <RGHT> = 114;
        <END> = 115; <DOWN> = 116; <PGDN> = 117;
        <INS> = 118; <DELE> = 119;
        <LWIN> = 133; <RWIN> = 134; <MENU> = 135;
    };
    xkb_types "complete" { include "complete" };
    xkb_compat "complete" { include "complete" };
    xkb_symbols "us" {
        include "pc+us+inet(evdev)"
        key <ESC> { [ Escape ] };
    };
};
"""

// ============================================================================
// Seat Capabilities
// ============================================================================

[<Flags>]
type SeatCapability =
    | None = 0u
    | Pointer = 1u
    | Keyboard = 2u
    | Touch = 4u

// ============================================================================
// Keyboard State
// ============================================================================

type KeyboardModifiers = {
    mutable Depressed: uint32   // Currently held
    mutable Latched: uint32     // One-shot (sticky)
    mutable Locked: uint32      // Toggle (Caps Lock, etc.)
    mutable Group: uint32       // Layout group
}

module KeyboardModifiers =
    let empty () = {
        Depressed = 0u
        Latched = 0u
        Locked = 0u
        Group = 0u
    }

// ============================================================================
// Wire Protocol Helpers
// ============================================================================

module private Wire =
    open System
    open System.Buffers.Binary

    let writeHeader (buf: byte[]) off objectId size opcode =
        BinaryPrimitives.WriteUInt32LittleEndian(Span(buf, off, 4), objectId)
        let sizeOp = (uint32 size <<< 16) ||| uint32 opcode
        BinaryPrimitives.WriteUInt32LittleEndian(Span(buf, off + 4, 4), sizeOp)
        off + 8

    let writeUint32 (buf: byte[]) off (v: uint32) =
        BinaryPrimitives.WriteUInt32LittleEndian(Span(buf, off, 4), v)
        off + 4

    let writeInt32 (buf: byte[]) off (v: int) =
        BinaryPrimitives.WriteInt32LittleEndian(Span(buf, off, 4), v)
        off + 4

    let writeString (buf: byte[]) off (s: string) =
        let bytes = Encoding.UTF8.GetBytes(s + "\x00")
        let len = bytes.Length
        let off = writeUint32 buf off (uint32 len)
        Array.Copy(bytes, 0, buf, off, len)
        off + ((len + 3) &&& ~~~3)

    let writeArray (buf: byte[]) off (arr: byte[]) =
        let off = writeUint32 buf off (uint32 arr.Length)
        Array.Copy(arr, 0, buf, off, arr.Length)
        off + ((arr.Length + 3) &&& ~~~3)

// ============================================================================
// Seat Events (server -> client)
// ============================================================================

module SeatEvents =
    open Wire

    /// wl_seat.capabilities (opcode 0) - writes at offset, returns new offset
    let capabilities (buf: byte[]) offset seatId caps =
        let off = writeHeader buf offset seatId 12 0
        writeUint32 buf off caps

    /// wl_seat.name (opcode 1)
    let name (buf: byte[]) offset seatId (name: string) =
        let nameLen = ((name.Length + 1 + 3) &&& ~~~3)
        let size = 8 + 4 + nameLen
        let off = writeHeader buf offset seatId size 1
        writeString buf off name

module KeyboardEvents =
    open System
    open System.Buffers.Binary
    open Wire

    /// wl_keyboard.keymap (opcode 0) - writes at offset, returns new offset
    /// Note: The fd is sent separately via SCM_RIGHTS
    let keymap (buf: byte[]) offset keyboardId format size =
        let off = writeHeader buf offset keyboardId 16 0
        let off = writeUint32 buf off format  // XKB_V1 = 1
        writeUint32 buf off size

    /// wl_keyboard.enter (opcode 1)
    let enter (buf: byte[]) offset keyboardId serial surfaceId (keys: uint32[]) =
        let keysLen = keys.Length * 4
        let size = 8 + 4 + 4 + 4 + keysLen
        let off = writeHeader buf offset keyboardId size 1
        let off = writeUint32 buf off serial
        let off = writeUint32 buf off surfaceId
        let off = writeUint32 buf off (uint32 keysLen)
        for i in 0..keys.Length-1 do
            BinaryPrimitives.WriteUInt32LittleEndian(Span(buf, off + i * 4, 4), keys.[i])
        off + keysLen

    /// wl_keyboard.leave (opcode 2)
    let leave (buf: byte[]) offset keyboardId serial surfaceId =
        let off = writeHeader buf offset keyboardId 16 2
        let off = writeUint32 buf off serial
        writeUint32 buf off surfaceId

    /// wl_keyboard.key (opcode 3)
    let key (buf: byte[]) offset keyboardId serial time keycode state =
        let off = writeHeader buf offset keyboardId 24 3
        let off = writeUint32 buf off serial
        let off = writeUint32 buf off time
        let off = writeUint32 buf off keycode
        writeUint32 buf off state

    /// wl_keyboard.modifiers (opcode 4)
    let modifiers (buf: byte[]) offset keyboardId serial depressed latched locked group =
        let off = writeHeader buf offset keyboardId 28 4
        let off = writeUint32 buf off serial
        let off = writeUint32 buf off depressed
        let off = writeUint32 buf off latched
        let off = writeUint32 buf off locked
        writeUint32 buf off group

    /// wl_keyboard.repeat_info (opcode 5)
    let repeatInfo (buf: byte[]) offset keyboardId rate delay =
        let off = writeHeader buf offset keyboardId 16 5
        let off = writeInt32 buf off rate
        writeInt32 buf off delay

module PointerEvents =
    open Wire

    /// wl_pointer.enter (opcode 0) - writes at offset, returns new offset
    let enter (buf: byte[]) offset pointerId serial surfaceId x y =
        let off = writeHeader buf offset pointerId 24 0
        let off = writeUint32 buf off serial
        let off = writeUint32 buf off surfaceId
        let off = writeInt32 buf off x  // Fixed point 24.8
        writeInt32 buf off y

    /// wl_pointer.leave (opcode 1)
    let leave (buf: byte[]) offset pointerId serial surfaceId =
        let off = writeHeader buf offset pointerId 16 1
        let off = writeUint32 buf off serial
        writeUint32 buf off surfaceId

    /// wl_pointer.motion (opcode 2)
    let motion (buf: byte[]) offset pointerId time x y =
        let off = writeHeader buf offset pointerId 20 2
        let off = writeUint32 buf off time
        let off = writeInt32 buf off x  // Fixed point 24.8
        writeInt32 buf off y

    /// wl_pointer.button (opcode 3)
    let button (buf: byte[]) offset pointerId serial time btn state =
        let off = writeHeader buf offset pointerId 24 3
        let off = writeUint32 buf off serial
        let off = writeUint32 buf off time
        let off = writeUint32 buf off btn
        writeUint32 buf off state

    /// wl_pointer.axis (opcode 4)
    let axis (buf: byte[]) offset pointerId time axisType value =
        let off = writeHeader buf offset pointerId 20 4
        let off = writeUint32 buf off time
        let off = writeUint32 buf off axisType
        writeInt32 buf off value  // Fixed point 24.8

    /// wl_pointer.frame (opcode 5) - v5+
    let frame (buf: byte[]) offset pointerId =
        writeHeader buf offset pointerId 8 5

module TouchEvents =
    open Wire

    /// wl_touch.down (opcode 0)
    let down (buf: byte[]) offset touchId serial time surfaceId touchIdVal x y =
        let off = writeHeader buf offset touchId 32 0
        let off = writeUint32 buf off serial
        let off = writeUint32 buf off time
        let off = writeUint32 buf off surfaceId
        let off = writeInt32 buf off touchIdVal
        let off = writeInt32 buf off x  // Fixed 24.8
        writeInt32 buf off y

    /// wl_touch.up (opcode 1)
    let up (buf: byte[]) offset touchId serial time touchIdVal =
        let off = writeHeader buf offset touchId 20 1
        let off = writeUint32 buf off serial
        let off = writeUint32 buf off time
        writeInt32 buf off touchIdVal

    /// wl_touch.motion (opcode 2)
    let motion (buf: byte[]) offset touchId time touchIdVal x y =
        let off = writeHeader buf offset touchId 24 2
        let off = writeUint32 buf off time
        let off = writeInt32 buf off touchIdVal
        let off = writeInt32 buf off x  // Fixed 24.8
        writeInt32 buf off y

    /// wl_touch.frame (opcode 3)
    let frame (buf: byte[]) offset touchId =
        writeHeader buf offset touchId 8 3

    /// wl_touch.cancel (opcode 4)
    let cancel (buf: byte[]) offset touchId =
        writeHeader buf offset touchId 8 4

    /// wl_touch.shape (opcode 5) - v6+
    let shape (buf: byte[]) offset touchId touchIdVal major minor =
        let off = writeHeader buf offset touchId 20 5
        let off = writeInt32 buf off touchIdVal
        let off = writeInt32 buf off major  // Fixed 24.8
        writeInt32 buf off minor

    /// wl_touch.orientation (opcode 6) - v6+
    let orientation (buf: byte[]) offset touchId touchIdVal angle =
        let off = writeHeader buf offset touchId 16 6
        let off = writeInt32 buf off touchIdVal
        writeInt32 buf off angle  // Fixed 24.8

// ============================================================================
// Output Events (for wl_output)
// ============================================================================

module OutputEvents =
    open Wire

    /// wl_output.geometry (opcode 0) - writes at offset, returns new offset
    let geometry (buf: byte[]) offset outputId x y physW physH subpixel (make: string) (model: string) transform =
        let makeLen = ((make.Length + 1 + 3) &&& ~~~3)
        let modelLen = ((model.Length + 1 + 3) &&& ~~~3)
        let size = 8 + 4 + 4 + 4 + 4 + 4 + 4 + makeLen + 4 + modelLen + 4
        let off = writeHeader buf offset outputId size 0
        let off = writeInt32 buf off x
        let off = writeInt32 buf off y
        let off = writeInt32 buf off physW
        let off = writeInt32 buf off physH
        let off = writeInt32 buf off subpixel
        let off = writeString buf off make
        let off = writeString buf off model
        writeInt32 buf off transform

    /// wl_output.mode (opcode 1)
    let mode (buf: byte[]) offset outputId flags width height refresh =
        let off = writeHeader buf offset outputId 24 1
        let off = writeUint32 buf off flags  // 0x1 = current, 0x2 = preferred
        let off = writeInt32 buf off width
        let off = writeInt32 buf off height
        writeInt32 buf off refresh  // mHz

    /// wl_output.done (opcode 2)
    let donev (buf: byte[]) offset outputId =
        writeHeader buf offset outputId 8 2

    /// wl_output.scale (opcode 3)
    let scale (buf: byte[]) offset outputId factor =
        let off = writeHeader buf offset outputId 12 3
        writeInt32 buf off factor
