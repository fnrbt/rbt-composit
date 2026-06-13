// Captures pointer/keyboard/scroll/clipboard from the container element and
// encodes them to the wire. Transport-agnostic: it sends through a callback so
// the same controller works for WHEP (DataChannel) and WS.

import { encClipboard, encKey, encMouseButton, encMouseMove, encScroll, keyMap, Modifier } from './protocol';

export interface InputCallbacks {
  send: (data: ArrayBuffer | ArrayBufferView) => void;
  isConnected: () => boolean;
  /** Focus state changes (the viewer shows/hides its "click to interact" overlay). */
  onFocusChange?: (focused: boolean) => void;
  /** First user interaction — used to unmute audio (autoplay-with-sound policy). */
  onFirstGesture?: () => void;
}

export class InputController {
  private hasFocus = false;
  private firstGesture = false;
  private held = { ctrl: false, shift: false, alt: false, meta: false };

  // Bound handlers (stable identities for add/removeEventListener).
  private readonly h: Record<string, (e: any) => void> = {};

  constructor(
    private container: HTMLElement,
    private canvas: HTMLCanvasElement,
    private cb: InputCallbacks,
  ) {
    this.h.mouseenter = () => this.container.focus();
    this.h.focus = () => { this.hasFocus = true; this.cb.onFocusChange?.(true); };
    this.h.blur = () => {
      if (this.cb.isConnected()) { setTimeout(() => this.container.focus(), 0); return; }
      this.hasFocus = false; this.cb.onFocusChange?.(false);
    };
    this.h.mousemove = (e: MouseEvent) => {
      const rect = this.canvas.getBoundingClientRect();
      this.cb.send(encMouseMove(
        Math.round((e.clientX - rect.left) * this.canvas.width / rect.width),
        Math.round((e.clientY - rect.top) * this.canvas.height / rect.height),
      ));
    };
    this.h.mousedown = (e: MouseEvent) => { e.preventDefault(); this.gesture(); this.container.focus(); this.cb.send(encMouseButton(e.button, true)); };
    this.h.mouseup = (e: MouseEvent) => { e.preventDefault(); this.cb.send(encMouseButton(e.button, false)); };
    this.h.contextmenu = (e: Event) => e.preventDefault();
    this.h.wheel = (e: WheelEvent) => {
      e.preventDefault();
      const clamp = (v: number) => Math.max(-32768, Math.min(32767, Math.round(v)));
      this.cb.send(encScroll(clamp(e.deltaX), clamp(e.deltaY)));
    };
    this.h.keydown = (e: KeyboardEvent) => this.key(e, true);
    this.h.keyup = (e: KeyboardEvent) => this.key(e, false);
    this.h.visibilitychange = () => { if (document.hidden) this.releaseModifiers(); };
    this.h.windowblur = () => this.releaseModifiers();
    this.h.paste = (e: ClipboardEvent) => {
      const text = (e.clipboardData || (window as any).clipboardData)?.getData('text');
      if (text) this.cb.send(encClipboard(text));
    };
  }

  private gesture(): void {
    if (!this.firstGesture) { this.firstGesture = true; this.cb.onFirstGesture?.(); }
  }

  private key(e: KeyboardEvent, down: boolean): void {
    if (!this.cb.isConnected() || !this.hasFocus) return;
    this.gesture();
    this.syncModifiers(e);
    const sc = keyMap[e.code];
    if (sc !== undefined) { e.preventDefault(); this.cb.send(encKey(sc, down)); }
  }

  private syncModifiers(e: KeyboardEvent): void {
    if (e.ctrlKey !== this.held.ctrl) { this.held.ctrl = e.ctrlKey; this.cb.send(encKey(Modifier.ctrl, e.ctrlKey)); }
    if (e.shiftKey !== this.held.shift) { this.held.shift = e.shiftKey; this.cb.send(encKey(Modifier.shift, e.shiftKey)); }
    if (e.altKey !== this.held.alt) { this.held.alt = e.altKey; this.cb.send(encKey(Modifier.alt, e.altKey)); }
    if (e.metaKey !== this.held.meta) { this.held.meta = e.metaKey; this.cb.send(encKey(Modifier.meta, e.metaKey)); }
  }

  private releaseModifiers(): void {
    for (const [k, sc] of Object.entries(Modifier) as [keyof typeof Modifier, number][]) {
      if (this.held[k]) { this.held[k] = false; this.cb.send(encKey(sc, false)); }
    }
  }

  attach(): void {
    this.container.setAttribute('tabindex', '0');
    this.container.addEventListener('mouseenter', this.h.mouseenter);
    this.container.addEventListener('focus', this.h.focus);
    this.container.addEventListener('blur', this.h.blur);
    this.container.addEventListener('mousemove', this.h.mousemove);
    this.container.addEventListener('mousedown', this.h.mousedown);
    this.container.addEventListener('mouseup', this.h.mouseup);
    this.container.addEventListener('contextmenu', this.h.contextmenu);
    this.container.addEventListener('wheel', this.h.wheel, { passive: false });
    document.addEventListener('keydown', this.h.keydown);
    document.addEventListener('keyup', this.h.keyup);
    document.addEventListener('visibilitychange', this.h.visibilitychange);
    document.addEventListener('paste', this.h.paste);
    window.addEventListener('blur', this.h.windowblur);
  }

  detach(): void {
    this.container.removeEventListener('mouseenter', this.h.mouseenter);
    this.container.removeEventListener('focus', this.h.focus);
    this.container.removeEventListener('blur', this.h.blur);
    this.container.removeEventListener('mousemove', this.h.mousemove);
    this.container.removeEventListener('mousedown', this.h.mousedown);
    this.container.removeEventListener('mouseup', this.h.mouseup);
    this.container.removeEventListener('contextmenu', this.h.contextmenu);
    this.container.removeEventListener('wheel', this.h.wheel);
    document.removeEventListener('keydown', this.h.keydown);
    document.removeEventListener('keyup', this.h.keyup);
    document.removeEventListener('visibilitychange', this.h.visibilitychange);
    document.removeEventListener('paste', this.h.paste);
    window.removeEventListener('blur', this.h.windowblur);
  }
}
