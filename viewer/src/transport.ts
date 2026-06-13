// Transports between the browser and the Composit compositor.
//
//  - WhepTransport  : primary. WebRTC video (+ optional Opus audio) over RTP,
//                     input/cursor/clipboard over an unreliable DataChannel.
//                     Signaling is a single authenticated WHEP POST.
//  - WsTransport    : fallback. Video as WebCodecs-decodable Annex-B over a
//                     WebSocket; same socket carries input + control.
//
// Both surface inbound binary messages via `onBinary`; the viewer decodes them.

export interface TransportCallbacks {
  onBinary: (data: Uint8Array) => void;
  onOpen: () => void;
  onClose: (reason: string) => void;
}

export interface Transport {
  readonly kind: 'whep' | 'ws';
  start(cb: TransportCallbacks): Promise<boolean>;
  /** Send an input/control message (low-latency; may be lossy on WHEP). */
  send(data: ArrayBuffer | ArrayBufferView): void;
  /** Send over a reliable+ordered path (for file transfer). */
  sendReliable(data: ArrayBuffer | ArrayBufferView): void;
  /** Bytes queued on the reliable path, for backpressure. */
  reliableBuffered(): number;
  stop(): void;
}

// ---------------------------------------------------------------------------
// WHEP (WebRTC)
// ---------------------------------------------------------------------------

export interface WhepOptions {
  /** WHEP signaling endpoint (POST sdp → answer). */
  url: string;
  /** Returns a single-use composit ticket for the X-Composit-Ticket header. */
  ticket: () => Promise<string>;
  /** Request a desktop audio track (Opus) alongside video. */
  audio: boolean;
}

export class WhepTransport implements Transport {
  readonly kind = 'whep' as const;
  private pc: RTCPeerConnection | null = null;
  private dc: RTCDataChannel | null = null;
  private fileDc: RTCDataChannel | null = null;
  private cb: TransportCallbacks | null = null;
  /** Offscreen sink for the RTP media stream; the viewer draws from it. */
  readonly videoEl: HTMLVideoElement;
  private onVideo: (el: HTMLVideoElement) => void;

  constructor(private opts: WhepOptions, onVideo: (el: HTMLVideoElement) => void) {
    this.onVideo = onVideo;
    this.videoEl = document.createElement('video');
    this.videoEl.autoplay = true;
    this.videoEl.muted = true; // required for autoplay; unmute() on first gesture
    (this.videoEl as any).playsInline = true;
  }

  async start(cb: TransportCallbacks): Promise<boolean> {
    this.cb = cb;
    if (!('RTCPeerConnection' in window)) return false;
    let ticket: string;
    try { ticket = await this.opts.ticket(); } catch { return false; }

    const pc = new RTCPeerConnection();
    this.pc = pc;
    pc.addTransceiver('video', { direction: 'recvonly' });
    if (this.opts.audio) pc.addTransceiver('audio', { direction: 'recvonly' });

    // Unreliable + unordered: input wants the freshest packet, not a resend.
    const dc = pc.createDataChannel('ctrl', { ordered: false, maxRetransmits: 0 });
    dc.binaryType = 'arraybuffer';
    this.dc = dc;
    dc.onopen = () => cb.onOpen();
    dc.onmessage = (e) => { if (e.data instanceof ArrayBuffer) cb.onBinary(new Uint8Array(e.data)); };
    // Reliable + ordered channel for file transfer (input rides the lossy one).
    const fileDc = pc.createDataChannel('files', { ordered: true });
    fileDc.binaryType = 'arraybuffer';
    this.fileDc = fileDc;
    fileDc.onmessage = (e) => { if (e.data instanceof ArrayBuffer) cb.onBinary(new Uint8Array(e.data)); };

    pc.ontrack = (e) => {
      // Both audio + video land in the same stream; attaching it to the offscreen
      // <video> plays both once unmuted, and gives us frames to draw.
      this.videoEl.srcObject = e.streams[0] ?? null;
      this.videoEl.play().catch(() => {});
      try {
        const recv = pc.getReceivers().find((r) => r.track && r.track.kind === 'video');
        if (recv) { (recv as any).jitterBufferTarget = 0; (recv as any).playoutDelayHint = 0; }
      } catch { /* not all browsers */ }
      if (e.track.kind === 'video') this.onVideo(this.videoEl);
    };
    pc.oniceconnectionstatechange = () => {
      const s = pc.iceConnectionState;
      if (s === 'failed' || s === 'disconnected') cb.onClose('ice ' + s);
    };

    try {
      const offer = await pc.createOffer();
      await pc.setLocalDescription(offer);
      const resp = await fetch(this.opts.url, {
        method: 'POST',
        headers: { 'Content-Type': 'application/sdp', 'X-Composit-Ticket': ticket },
        body: pc.localDescription!.sdp,
      });
      if (!resp.ok) { this.stop(); return false; }
      const answer = await resp.text();
      await pc.setRemoteDescription({ type: 'answer', sdp: answer });
      return true;
    } catch {
      this.stop();
      return false;
    }
  }

  send(data: ArrayBuffer | ArrayBufferView): void {
    if (this.dc && this.dc.readyState === 'open') {
      try { this.dc.send(data as any); } catch { /* drop */ }
    }
  }

  sendReliable(data: ArrayBuffer | ArrayBufferView): void {
    const ch = this.fileDc && this.fileDc.readyState === 'open' ? this.fileDc : this.dc;
    if (ch && ch.readyState === 'open') { try { ch.send(data as any); } catch { /* drop */ } }
  }

  reliableBuffered(): number { return this.fileDc?.bufferedAmount ?? 0; }

  /** Enable audio playback. Call from a user gesture (autoplay-with-sound policy). */
  unmute(): void {
    this.videoEl.muted = false;
    this.videoEl.play().catch(() => {});
  }

  /** WebRTC inbound-rtp diagnostics for the stats line. */
  async inboundVideoStats(): Promise<any> {
    if (!this.pc) return null;
    let info: any = null;
    try { (await this.pc.getStats()).forEach((s: any) => { if (s.type === 'inbound-rtp' && s.kind === 'video') info = s; }); } catch { /* */ }
    return info;
  }

  get iceState(): string { return this.pc?.iceConnectionState ?? '-'; }
  get dcState(): string { return this.dc?.readyState ?? '-'; }

  stop(): void {
    if (this.fileDc) { try { this.fileDc.close(); } catch { /* */ } this.fileDc = null; }
    if (this.dc) { try { this.dc.close(); } catch { /* */ } this.dc = null; }
    if (this.pc) { try { this.pc.close(); } catch { /* */ } this.pc = null; }
    try { (this.videoEl.srcObject as MediaStream | null)?.getTracks().forEach((t) => t.stop()); } catch { /* */ }
    this.videoEl.srcObject = null;
  }
}

// ---------------------------------------------------------------------------
// WebSocket (WebCodecs fallback)
// ---------------------------------------------------------------------------

export interface WsOptions {
  /** WebSocket URL (e.g. wss://host/desktop/ws). */
  url: string;
  /** Auth token sent as the first frame ([0xFA, ...utf8]). */
  token: () => Promise<string>;
}

export class WsTransport implements Transport {
  readonly kind = 'ws' as const;
  private ws: WebSocket | null = null;

  constructor(private opts: WsOptions) {}

  async start(cb: TransportCallbacks): Promise<boolean> {
    let token: string;
    try { token = await this.opts.token(); } catch { return false; }
    return new Promise<boolean>((resolve) => {
      let settled = false;
      const ws = new WebSocket(this.opts.url);
      ws.binaryType = 'arraybuffer';
      this.ws = ws;
      ws.onopen = () => {
        const tb = new TextEncoder().encode(token);
        const auth = new Uint8Array(1 + tb.length);
        auth[0] = 0xfa; auth.set(tb, 1);
        try { ws.send(auth); } catch { /* */ }
        cb.onOpen();
        if (!settled) { settled = true; resolve(true); }
      };
      ws.onmessage = (e) => { if (e.data instanceof ArrayBuffer) cb.onBinary(new Uint8Array(e.data)); };
      ws.onclose = () => { cb.onClose('ws closed'); if (!settled) { settled = true; resolve(false); } };
      ws.onerror = () => { if (!settled) { settled = true; resolve(false); } };
    });
  }

  send(data: ArrayBuffer | ArrayBufferView): void {
    if (this.ws && this.ws.readyState === WebSocket.OPEN) {
      try { this.ws.send(data as any); } catch { /* */ }
    }
  }

  sendReliable(data: ArrayBuffer | ArrayBufferView): void { this.send(data); } // WS is reliable+ordered
  reliableBuffered(): number { return this.ws?.bufferedAmount ?? 0; }

  stop(): void {
    if (this.ws) { try { this.ws.close(); } catch { /* */ } this.ws = null; }
  }
}
