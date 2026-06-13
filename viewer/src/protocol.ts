// Wire protocol shared with the Composit compositor: server→client binary frame
// types, client→server input message types, and the keyboard/cursor maps.

/** Server→client binary message types (first byte). */
export const MsgType = {
  Video: 0x00, // [0x00, keyframeFlag, ts:u32le, Annex-B NAL]
  CursorShape: 0x01, // [0x01, wp_cursor_shape enum]
  Bitmap: 0x02, // [0x02, w:u16, h:u16, ts:u32, RGBA]
  PointerWarp: 0x03, // [0x03, x:u16, y:u16]
  CursorImage: 0x04, // [0x04, w:u16, h:u16, hotX:u16, hotY:u16, RGBA]
  Clipboard: 0x09, // [0x09, len:u32le, utf8] — desktop→browser clipboard
} as const;

/** Client→server input message types. */
export const InputType = {
  MouseMove: 1,
  MouseButton: 2,
  KeyDown: 3,
  KeyUp: 4,
  Scroll: 5,
  SetClipboard: 9, // [9, len:u32le, utf8] — browser→desktop clipboard
  SetResolution: 10, // [10, w:u16le, h:u16le] — dynamic resolution request
  FileBegin: 11, // [11, id:u32le, nameLen:u16le, name, size:u32le]
  FileChunk: 12, // [12, id:u32le, bytes…]
  FileEnd: 13, // [13, id:u32le]
} as const;

/** Client→server control messages (sent over the WS path). */
export const ClientControl = {
  RequestKeyframe: 0x06,
  SetAllKeyframes: 0x07, // [0x07, 1]
  SetBitmapFallback: 0x08, // [0x08, 1]
} as const;

// Browser KeyboardEvent.code → Linux evdev scancode.
export const keyMap: Record<string, number> = {
  Escape: 1, Digit1: 2, Digit2: 3, Digit3: 4, Digit4: 5, Digit5: 6, Digit6: 7, Digit7: 8, Digit8: 9, Digit9: 10,
  Digit0: 11, Minus: 12, Equal: 13, Backspace: 14, Tab: 15, KeyQ: 16, KeyW: 17, KeyE: 18, KeyR: 19, KeyT: 20,
  KeyY: 21, KeyU: 22, KeyI: 23, KeyO: 24, KeyP: 25, BracketLeft: 26, BracketRight: 27, Enter: 28, ControlLeft: 29,
  KeyA: 30, KeyS: 31, KeyD: 32, KeyF: 33, KeyG: 34, KeyH: 35, KeyJ: 36, KeyK: 37, KeyL: 38, Semicolon: 39,
  Quote: 40, Backquote: 41, ShiftLeft: 42, Backslash: 43, KeyZ: 44, KeyX: 45, KeyC: 46, KeyV: 47, KeyB: 48,
  KeyN: 49, KeyM: 50, Comma: 51, Period: 52, Slash: 53, ShiftRight: 54, NumpadMultiply: 55, AltLeft: 56, Space: 57,
  CapsLock: 58, F1: 59, F2: 60, F3: 61, F4: 62, F5: 63, F6: 64, F7: 65, F8: 66, F9: 67, F10: 68,
  NumLock: 69, ScrollLock: 70, Numpad7: 71, Numpad8: 72, Numpad9: 73, NumpadSubtract: 74, Numpad4: 75, Numpad5: 76,
  Numpad6: 77, NumpadAdd: 78, Numpad1: 79, Numpad2: 80, Numpad3: 81, Numpad0: 82, NumpadDecimal: 83, F11: 87, F12: 88,
  NumpadEnter: 96, ControlRight: 97, NumpadDivide: 98, AltRight: 100, Home: 102, ArrowUp: 103, PageUp: 104,
  ArrowLeft: 105, ArrowRight: 106, End: 107, ArrowDown: 108, PageDown: 109, Insert: 110, Delete: 111,
  MetaLeft: 125, MetaRight: 126, ContextMenu: 127,
};

/** evdev scancodes for the modifier keys (used to sync held state). */
export const Modifier = { ctrl: 29, shift: 42, alt: 56, meta: 125 } as const;

// wp_cursor_shape enum → CSS cursor.
export const cursorMap: Record<number, string> = {
  0: 'none', 1: 'default', 2: 'context-menu', 3: 'help', 4: 'pointer', 5: 'progress', 6: 'wait', 7: 'cell',
  8: 'crosshair', 9: 'text', 10: 'vertical-text', 11: 'alias', 12: 'copy', 13: 'move', 14: 'no-drop',
  15: 'not-allowed', 16: 'grab', 17: 'grabbing', 18: 'e-resize', 19: 'n-resize', 20: 'ne-resize', 21: 'nw-resize',
  22: 's-resize', 23: 'se-resize', 24: 'sw-resize', 25: 'w-resize', 26: 'ew-resize', 27: 'ns-resize',
  28: 'nesw-resize', 29: 'nwse-resize', 30: 'col-resize', 31: 'row-resize', 32: 'all-scroll', 33: 'zoom-in',
  34: 'zoom-out', 255: 'default',
};

// --- input encoders (return the bytes to send over the active transport) ---

export function encMouseMove(x: number, y: number): ArrayBuffer {
  const v = new DataView(new ArrayBuffer(5));
  v.setUint8(0, InputType.MouseMove); v.setInt16(1, x, true); v.setInt16(3, y, true);
  return v.buffer;
}
export function encMouseButton(button: number, pressed: boolean): ArrayBuffer {
  const v = new DataView(new ArrayBuffer(3));
  v.setUint8(0, InputType.MouseButton); v.setUint8(1, [1, 3, 2][button] ?? 1); v.setUint8(2, pressed ? 1 : 0);
  return v.buffer;
}
export function encKey(scancode: number, down: boolean): ArrayBuffer {
  const v = new DataView(new ArrayBuffer(5));
  v.setUint8(0, down ? InputType.KeyDown : InputType.KeyUp); v.setUint32(1, scancode, true);
  return v.buffer;
}
export function encScroll(dx: number, dy: number): ArrayBuffer {
  const v = new DataView(new ArrayBuffer(5));
  v.setUint8(0, InputType.Scroll); v.setInt16(1, dx, true); v.setInt16(3, dy, true);
  return v.buffer;
}
export function encResolution(w: number, h: number): ArrayBuffer {
  const v = new DataView(new ArrayBuffer(5));
  v.setUint8(0, InputType.SetResolution);
  v.setUint16(1, w, true); v.setUint16(3, h, true);
  return v.buffer;
}
export function encFileBegin(id: number, name: string, size: number): ArrayBuffer {
  const nb = new TextEncoder().encode(name);
  const out = new Uint8Array(11 + nb.length);
  const v = new DataView(out.buffer);
  v.setUint8(0, InputType.FileBegin);
  v.setUint32(1, id, true);
  v.setUint16(5, nb.length, true);
  out.set(nb, 7);
  v.setUint32(7 + nb.length, size, true);
  return out.buffer;
}
export function encFileChunk(id: number, bytes: ArrayBuffer): ArrayBuffer {
  const data = new Uint8Array(bytes);
  const out = new Uint8Array(5 + data.length);
  new DataView(out.buffer).setUint8(0, InputType.FileChunk);
  new DataView(out.buffer).setUint32(1, id, true);
  out.set(data, 5);
  return out.buffer;
}
export function encFileEnd(id: number): ArrayBuffer {
  const v = new DataView(new ArrayBuffer(5));
  v.setUint8(0, InputType.FileEnd);
  v.setUint32(1, id, true);
  return v.buffer;
}
export function encClipboard(text: string): ArrayBuffer {
  const tb = new TextEncoder().encode(text);
  const out = new Uint8Array(5 + tb.length);
  out[0] = InputType.SetClipboard;
  out[1] = tb.length & 0xff; out[2] = (tb.length >> 8) & 0xff;
  out[3] = (tb.length >> 16) & 0xff; out[4] = (tb.length >> 24) & 0xff;
  out.set(tb, 5);
  return out.buffer;
}
