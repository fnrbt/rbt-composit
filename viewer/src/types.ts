export interface ViewerOptions {
  /** Canvas the desktop is rendered into. */
  canvas: HTMLCanvasElement;
  /** Element that receives focus + input + cursor styling (often the canvas wrapper). */
  container: HTMLElement;
  /** Optional element whose size drives aspect-fit canvas resizing. */
  wrap?: HTMLElement;

  /** Returns a single-use composit ticket (WHEP) / token (WS). Required. */
  ticket: () => Promise<string>;

  /** WHEP signaling endpoint. Default '/desktop/whep'. */
  whepUrl?: string;
  /** WebSocket fallback URL (e.g. '/desktop/ws'). If omitted, no WS fallback. */
  wsUrl?: string;

  /** Stream desktop audio (Opus). Default true. */
  audio?: boolean;

  /**
   * Resolution mode (default 'scaled'):
   *  - 'scaled':  desktop renders at a fixed `width`×`height`; the canvas is
   *               CSS-scaled to fit the viewport (works everywhere, may blur).
   *  - 'dynamic': the desktop output follows the viewport size 1:1 (crisp) — the
   *               viewer asks the compositor to resize on layout changes.
   */
  resolution?: 'scaled' | 'dynamic';
  /** Max output dimensions in 'dynamic' mode. Default 3840×2160. */
  maxWidth?: number;
  maxHeight?: number;

  /** Internal canvas resolution. Default 1920×1080. */
  width?: number;
  height?: number;

  /** Reconnect automatically on transport failure. Default true. */
  autoReconnect?: boolean;

  // --- events ---
  onStatus?: (status: string) => void;
  onStats?: (stats: string) => void;
  /** True when no composit ticket is available (host should prompt the user). */
  onNeedToken?: (need: boolean) => void;
  /** Desktop→browser clipboard text (also written to navigator.clipboard). */
  onClipboard?: (text: string) => void;
  /** Container focus changes — hosts use this to toggle a "click to interact" overlay. */
  onFocus?: (focused: boolean) => void;

  /** Tag shown in the stats line. */
  clientBuild?: string;
}

export type StreamMode = 'webrtc' | 'bitmap' | 'all-IDR' | 'delta';
