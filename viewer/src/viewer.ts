// DesktopViewer — framework-agnostic engine for the Composit remote desktop.
// Connects via WHEP (WebRTC video + optional Opus audio + DataChannel input),
// falling back to WebSocket + WebCodecs; renders to a canvas; captures input;
// syncs the clipboard. Ported from wand/frontend/src/routes/desktop.tsx and
// extended with audio + clipboard + a real WS fallback.

import { buildAVCConfig, nalType, nalUnitsToAVCC, parseNALUnits } from './h264';
import { InputController } from './input';
import { ClientControl, MsgType, cursorMap, encClipboard, encFileBegin, encFileChunk, encFileEnd, encResolution } from './protocol';
import { Transport, WhepTransport, WsTransport } from './transport';
import type { StreamMode, ViewerOptions } from './types';

export class DesktopViewer {
  private readonly canvas: HTMLCanvasElement;
  private readonly ctx: CanvasRenderingContext2D;
  private readonly container: HTMLElement;
  private readonly clientBuild: string;

  private input: InputController;
  private transport: Transport | null = null;
  private whep: WhepTransport | null = null;
  private mode: 'whep' | 'ws' = 'whep';

  // decode (WS path)
  private decoder: VideoDecoder | null = null;
  private decoderMode: 'avcc' | 'annexb' = 'annexb';
  private decoderCodec: string | null = null;
  private decoderDescription: Uint8Array | null = null;
  private waitingForKeyframe = true;
  private usingBitmapFallback = false;
  private compatAllKeyframes = false;
  private decoderErrorCount = 0;
  private lastDecoderError = '';
  private noOutputRecoveryCount = 0;
  private lastKeyframeRequestTime = 0;

  // stats / watchdog
  private frameCount = 0;
  private lastFpsTime = 0;
  private fps = 0;
  private decodedFrameTotal = 0;
  private videoMessageTotal = 0;
  private lastOutputTime = 0;
  private lastVideoMessageTime = 0;
  private submittedChunkTotal = 0;
  private decoderConfiguredTime = 0;
  private lastSubmittedTime = 0;

  private connected = false;
  private disposed = false;
  private webrtcActive = false;
  private rafId = 0;
  private reconnectTimer: ReturnType<typeof setTimeout> | null = null;
  private statsTimer: ReturnType<typeof setInterval> | null = null;
  private watchdog: ReturnType<typeof setInterval> | null = null;

  private cursorCanvas: HTMLCanvasElement | null = null;
  private readonly bitmapBuf = document.createElement('canvas');
  private readonly bitmapCtx: CanvasRenderingContext2D;

  constructor(private opts: ViewerOptions) {
    this.canvas = opts.canvas;
    this.canvas.width = opts.width ?? 1920;
    this.canvas.height = opts.height ?? 1080;
    this.ctx = this.canvas.getContext('2d')!;
    this.bitmapCtx = this.bitmapBuf.getContext('2d')!;
    this.container = opts.container;
    this.clientBuild = opts.clientBuild ?? '@composit/desktop-viewer';
    this.lastFpsTime = performance.now();

    this.input = new InputController(this.container, this.canvas, {
      send: (d) => this.transport?.send(d),
      isConnected: () => this.connected,
      onFocusChange: (f) => this.opts.onFocus?.(f),
      onFirstGesture: () => { if (this.mode === 'whep') this.whep?.unmute(); },
    });
  }

  private dynamicTimer: ReturnType<typeof setTimeout> | null = null;
  private get dynamic(): boolean { return (this.opts.resolution ?? 'scaled') === 'dynamic'; }

  // --- file drop (browser → desktop) ---
  private nextFileId = 1;
  private onDragOver = (e: DragEvent) => { e.preventDefault(); };
  private onDrop = (e: DragEvent) => {
    e.preventDefault();
    const files = e.dataTransfer?.files;
    if (files) for (let i = 0; i < files.length; i++) void this.uploadFile(files[i]);
  };

  /** Stream a dropped file to the desktop over the reliable channel (lazy, backpressured). */
  private async uploadFile(file: File): Promise<void> {
    const id = this.nextFileId++ & 0xffffffff;
    const CHUNK = 60 * 1024;
    this.setStatus(`Uploading ${file.name}…`);
    this.transport?.sendReliable(encFileBegin(id, file.name, file.size));
    for (let off = 0; off < file.size; off += CHUNK) {
      while ((this.transport?.reliableBuffered() ?? 0) > 4 * 1024 * 1024) {
        await new Promise((r) => setTimeout(r, 20)); // don't outrun the channel
      }
      const buf = await file.slice(off, Math.min(off + CHUNK, file.size)).arrayBuffer();
      this.transport?.sendReliable(encFileChunk(id, buf));
    }
    this.transport?.sendReliable(encFileEnd(id));
    this.setStatus(`Sent ${file.name}`);
  }

  /** Attach listeners, size the canvas, and connect. */
  start(): void {
    this.input.attach();
    this.container.addEventListener('dragover', this.onDragOver);
    this.container.addEventListener('drop', this.onDrop);
    if (this.opts.wrap) window.addEventListener('resize', this.resize);
    if (this.dynamic) this.applyDynamicSize(); else this.resize();
    this.statsTimer = setInterval(() => void this.tickStats(), 1000);
    this.watchdog = setInterval(() => this.tickWatchdog(), 750);
    void this.connect();
  }

  /** Tear everything down. */
  destroy(): void {
    this.disposed = true;
    if (this.reconnectTimer) clearTimeout(this.reconnectTimer);
    if (this.statsTimer) clearInterval(this.statsTimer);
    if (this.watchdog) clearInterval(this.watchdog);
    if (this.rafId) cancelAnimationFrame(this.rafId);
    this.input.detach();
    this.container.removeEventListener('dragover', this.onDragOver);
    this.container.removeEventListener('drop', this.onDrop);
    if (this.opts.wrap) window.removeEventListener('resize', this.resize);
    this.transport?.stop();
    this.closeDecoder();
  }

  /** Send clipboard text to the desktop (browser→desktop), e.g. from a button. */
  sendClipboard(text: string): void {
    this.transport?.send(encClipboard(text));
  }

  /** Ask the compositor to resize its output (used by 'dynamic' mode). */
  setResolution(w: number, h: number): void {
    this.transport?.send(encResolution(w, h));
  }

  // --- connection ---------------------------------------------------------

  private setStatus(s: string) { this.opts.onStatus?.(s); }

  private scheduleReconnect(delayMs: number) {
    if (!(this.opts.autoReconnect ?? true)) return;
    if (this.reconnectTimer) clearTimeout(this.reconnectTimer);
    this.reconnectTimer = setTimeout(() => { this.reconnectTimer = null; if (!this.disposed) void this.connect(); }, delayMs);
  }

  private async connect(): Promise<void> {
    if (this.disposed) return;
    let ticket: string;
    try { ticket = await this.opts.ticket(); }
    catch (e: any) { this.opts.onNeedToken?.(true); this.setStatus(e?.message || 'No composit token set.'); return; }
    this.opts.onNeedToken?.(false);
    this.setStatus('Connecting…');
    this.connected = true;
    this.decodedFrameTotal = 0; this.lastOutputTime = performance.now();

    const ticketFn = async () => ticket;
    const cb = {
      onBinary: (d: Uint8Array) => this.handleBinaryMessage(d),
      onOpen: () => { if (!this.webrtcActive) this.setStatus('Connected — waiting for video…'); if (this.dynamic) this.applyDynamicSize(); },
      onClose: (reason: string) => {
        if (this.disposed) return;
        this.setStatus('Disconnected (' + reason + ') — reconnecting…');
        this.connected = false; this.teardownTransport(); this.scheduleReconnect(1500);
      },
    };

    // WHEP first.
    if ('RTCPeerConnection' in window) {
      this.mode = 'whep';
      const whep = new WhepTransport(
        { url: this.opts.whepUrl ?? '/desktop/whep', ticket: ticketFn, audio: this.opts.audio ?? true },
        (el) => { this.webrtcActive = true; this.startWhepDrawLoop(el); if (this.decodedFrameTotal === 0) this.setStatus('Video track received — decoding…'); },
      );
      this.whep = whep; this.transport = whep;
      if (await whep.start(cb)) return;
    }

    // WS fallback.
    if (this.opts.wsUrl) {
      this.mode = 'ws'; this.whep = null;
      const ws = new WsTransport({ url: this.opts.wsUrl, token: ticketFn });
      this.transport = ws;
      this.initDecoder();
      if (await ws.start(cb)) return;
    }

    this.connected = false; this.scheduleReconnect(2000);
  }

  private teardownTransport(): void {
    this.webrtcActive = false;
    if (this.rafId) { cancelAnimationFrame(this.rafId); this.rafId = 0; }
    this.transport?.stop();
    this.transport = null; this.whep = null;
  }

  // --- WHEP render --------------------------------------------------------

  private startWhepDrawLoop(videoEl: HTMLVideoElement): void {
    const draw = () => {
      if (this.disposed || !this.webrtcActive) return;
      if (videoEl.videoWidth > 0) {
        this.ctx.drawImage(videoEl, 0, 0, this.canvas.width, this.canvas.height);
        if (this.decodedFrameTotal === 0) this.setStatus('Streaming (WebRTC)');
        this.tickFrame();
      }
      if ('requestVideoFrameCallback' in videoEl) (videoEl as any).requestVideoFrameCallback(draw);
    };
    if ('requestVideoFrameCallback' in videoEl) (videoEl as any).requestVideoFrameCallback(draw);
    else {
      const loop = () => { if (this.disposed) { this.rafId = 0; return; } draw(); this.rafId = requestAnimationFrame(loop); };
      if (!this.rafId) this.rafId = requestAnimationFrame(loop);
    }
  }

  private tickFrame(): void {
    this.frameCount++; this.decodedFrameTotal++; this.lastOutputTime = performance.now();
    const now = performance.now();
    if (now - this.lastFpsTime >= 1000) { this.fps = this.frameCount; this.frameCount = 0; this.lastFpsTime = now; }
  }

  // --- inbound binary messages -------------------------------------------

  private handleBinaryMessage(data: Uint8Array): void {
    if (data.length < 2) return;
    const t = data[0];
    if (t === MsgType.CursorShape) { this.container.style.cursor = cursorMap[data[1]] || 'default'; return; }
    if (t === MsgType.CursorImage && data.length >= 9) { this.applyCursorImage(data); return; }
    if (t === MsgType.Clipboard && data.length >= 5) {
      const len = data[1] | (data[2] << 8) | (data[3] << 16) | (data[4] << 24);
      const text = new TextDecoder().decode(data.subarray(5, 5 + len));
      this.opts.onClipboard?.(text);
      try { navigator.clipboard?.writeText(text); } catch { /* */ }
      return;
    }
    // Video paths only matter on the WS transport (WHEP video is RTP).
    if (this.mode !== 'ws') return;
    if (t === MsgType.Bitmap) { this.videoMessageTotal++; this.lastVideoMessageTime = performance.now(); this.drawBitmapFrame(data); return; }
    if (t === MsgType.Video && data.length >= 6) this.decodeVideo(data);
  }

  private applyCursorImage(data: Uint8Array): void {
    const w = data[1] | (data[2] << 8), h = data[3] | (data[4] << 8);
    const hx = data[5] | (data[6] << 8), hy = data[7] | (data[8] << 8);
    if (w === 0 || h === 0 || data.length < 9 + w * h * 4) { this.container.style.cursor = 'default'; return; }
    if (!this.cursorCanvas) this.cursorCanvas = document.createElement('canvas');
    this.cursorCanvas.width = w; this.cursorCanvas.height = h;
    const rgba = new Uint8ClampedArray(w * h * 4);
    rgba.set(data.subarray(9, 9 + w * h * 4));
    this.cursorCanvas.getContext('2d')!.putImageData(new ImageData(rgba, w, h), 0, 0);
    this.container.style.cursor = `url(${this.cursorCanvas.toDataURL('image/png')}) ${hx} ${hy}, auto`;
  }

  // --- WebCodecs decode (WS path) ----------------------------------------

  private send(bytes: Uint8Array): void { this.transport?.send(bytes); }
  private closeDecoder(): void { if (this.decoder) { try { this.decoder.close(); } catch { /* */ } this.decoder = null; } }

  private initDecoder(): void {
    if (!('VideoDecoder' in window)) {
      this.setStatus(window.isSecureContext ? 'Error: WebCodecs not available' : 'Error: WebCodecs requires HTTPS.');
      return;
    }
    this.setStatus('Waiting for keyframe to configure decoder…');
  }

  private requestFreshKeyframe(message: string, force = false): void {
    const now = performance.now();
    if (!force && now - this.lastKeyframeRequestTime < 350) return;
    this.lastKeyframeRequestTime = now;
    this.waitingForKeyframe = true;
    this.submittedChunkTotal = 0; this.decoderConfiguredTime = 0; this.lastSubmittedTime = 0;
    this.closeDecoder();
    this.setStatus(message + ' — requesting keyframe');
    this.send(new Uint8Array([ClientControl.RequestKeyframe]));
  }

  private enableCompatibilityStream(message: string): void {
    if (!this.compatAllKeyframes) { this.compatAllKeyframes = true; this.send(new Uint8Array([ClientControl.SetAllKeyframes, 0x01])); }
    this.requestFreshKeyframe(message + ' — all-keyframe compatibility stream', true);
  }

  private enableBitmapFallback(message: string): void {
    if (!this.usingBitmapFallback) { this.usingBitmapFallback = true; this.closeDecoder(); this.send(new Uint8Array([ClientControl.SetBitmapFallback, 0x01])); }
    this.waitingForKeyframe = false;
    this.setStatus(message + ' — bitmap fallback');
  }

  private createDecoder(description: Uint8Array, sps: Uint8Array): boolean {
    const codec = 'avc1.' + [sps[1], sps[2], sps[3]].map((b) => b.toString(16).padStart(2, '0')).join('');
    this.decoder = new VideoDecoder({
      output: (frame) => {
        this.ctx.drawImage(frame, 0, 0, this.canvas.width, this.canvas.height);
        frame.close();
        this.noOutputRecoveryCount = 0; this.setStatus('Streaming'); this.tickFrame();
      },
      error: (e: any) => {
        this.decoderErrorCount++; this.lastDecoderError = e.message || String(e);
        const failed = this.decoderMode; this.decoderMode = failed === 'avcc' ? 'annexb' : 'avcc';
        const message = 'Decoder error in ' + failed + ': ' + this.lastDecoderError + ' — retrying ' + this.decoderMode;
        if (this.decoderErrorCount >= 2) this.enableCompatibilityStream(message); else this.requestFreshKeyframe(message);
      },
    });
    const config: any = { codec, codedWidth: this.canvas.width, codedHeight: this.canvas.height, optimizeForLatency: true };
    if (this.decoderMode === 'avcc') { config.description = description; config.avc = { format: 'avc' }; }
    else config.avc = { format: 'annexb' };
    try { this.decoder.configure(config); }
    catch (e: any) {
      try { this.decoder.close(); } catch { /* */ }
      this.decoder = null; this.decoderErrorCount++; this.lastDecoderError = e.message || String(e);
      this.decoderMode = this.decoderMode === 'avcc' ? 'annexb' : 'avcc';
      const message = 'Decoder configure failed: ' + this.lastDecoderError + ' — retrying ' + this.decoderMode;
      if (this.decoderErrorCount >= 2) this.enableCompatibilityStream(message); else this.requestFreshKeyframe(message);
      return false;
    }
    this.decoderCodec = codec; this.decoderConfiguredTime = performance.now(); this.submittedChunkTotal = 0; this.lastSubmittedTime = 0;
    this.setStatus('Decoder ready (' + codec + ', ' + this.decoderMode + ')');
    return true;
  }

  private decodeVideo(data: Uint8Array): void {
    if (this.usingBitmapFallback) return;
    this.videoMessageTotal++; this.lastVideoMessageTime = performance.now();
    const isKeyframe = data[1] === 0;
    if (this.waitingForKeyframe && !isKeyframe) return;
    const timestampMs = data[2] | (data[3] << 8) | (data[4] << 16) | (data[5] << 24);
    const annexB = data.subarray(6);
    const nalUnits = parseNALUnits(annexB);
    if (isKeyframe) {
      const sps = nalUnits.find((u) => nalType(u) === 7);
      const pps = nalUnits.find((u) => nalType(u) === 8);
      if (sps && pps) {
        const desc = buildAVCConfig(sps, pps);
        if (!this.decoder || this.decoder.state === 'closed') { if (!this.createDecoder(desc, sps)) return; }
        this.decoderDescription = desc; this.waitingForKeyframe = false;
      } else return;
    }
    if (!this.decoder || this.decoder.state === 'closed') return;
    if (this.decoder.decodeQueueSize > 5 && !isKeyframe) return;
    if (this.decoder.decodeQueueSize > 10) {
      this.decoder.reset();
      this.decoder.configure({
        codec: this.decoderCodec!, codedWidth: this.canvas.width, codedHeight: this.canvas.height, optimizeForLatency: true,
        ...(this.decoderMode === 'avcc' ? { description: this.decoderDescription!, avc: { format: 'avc' } } : { avc: { format: 'annexb' } }),
      } as any);
      this.waitingForKeyframe = true; return;
    }
    let chunkData: Uint8Array;
    if (this.decoderMode === 'annexb') chunkData = annexB;
    else {
      const videoNals = nalUnits.filter((u) => { const ty = nalType(u); return ty !== 7 && ty !== 8 && ty !== 6; });
      if (videoNals.length === 0) return;
      chunkData = nalUnitsToAVCC(videoNals);
    }
    try {
      this.decoder.decode(new EncodedVideoChunk({ type: isKeyframe ? 'key' : 'delta', timestamp: timestampMs * 1000, data: chunkData }));
      this.submittedChunkTotal++; this.lastSubmittedTime = performance.now();
      if (isKeyframe) this.setStatus(this.decodedFrameTotal > 0 ? 'Streaming' : 'Decoding video…');
    } catch (e: any) {
      this.decoderErrorCount++; this.lastDecoderError = e.message || String(e);
      this.setStatus('Decode error: ' + this.lastDecoderError); this.waitingForKeyframe = true;
      if (this.decoderErrorCount >= 2) this.enableCompatibilityStream('Decode submit failed: ' + this.lastDecoderError);
      else this.requestFreshKeyframe('Decode submit failed: ' + this.lastDecoderError);
    }
  }

  private drawBitmapFrame(data: Uint8Array): void {
    if (data.length < 9) return;
    const w = data[1] | (data[2] << 8), h = data[3] | (data[4] << 8);
    const payload = data.subarray(9);
    if (w <= 0 || h <= 0 || payload.length < w * h * 4) return;
    if (this.bitmapBuf.width !== w || this.bitmapBuf.height !== h) { this.bitmapBuf.width = w; this.bitmapBuf.height = h; }
    const pixels = new Uint8ClampedArray(w * h * 4);
    pixels.set(payload.subarray(0, pixels.length));
    this.bitmapCtx.putImageData(new ImageData(pixels, w, h), 0, 0);
    this.ctx.imageSmoothingEnabled = true; this.ctx.imageSmoothingQuality = 'medium';
    this.ctx.drawImage(this.bitmapBuf, 0, 0, this.canvas.width, this.canvas.height);
    this.setStatus('Streaming bitmap fallback'); this.tickFrame();
  }

  // --- sizing / stats / watchdog -----------------------------------------

  private resize = (): void => {
    if (this.dynamic) {
      if (this.dynamicTimer) clearTimeout(this.dynamicTimer);
      this.dynamicTimer = setTimeout(() => { this.dynamicTimer = null; this.applyDynamicSize(); }, 250);
    } else this.scaledResize();
  };

  /** 'scaled' mode: keep a fixed canvas resolution, CSS-fit it to the viewport. */
  private scaledResize(): void {
    const wrap = this.opts.wrap;
    if (!wrap) return;
    const maxW = wrap.clientWidth - 24, maxH = wrap.clientHeight - 70;
    const aspect = this.canvas.width / this.canvas.height;
    let w = maxW, h = w / aspect;
    if (h > maxH) { h = maxH; w = h * aspect; }
    this.canvas.style.width = Math.round(w) + 'px';
    this.canvas.style.height = Math.round(h) + 'px';
  }

  /** 'dynamic' mode: size the canvas to the viewport 1:1 and ask the desktop to match. */
  private applyDynamicSize(): void {
    const wrap = this.opts.wrap;
    const availW = wrap ? wrap.clientWidth - 24 : this.canvas.clientWidth;
    const availH = wrap ? wrap.clientHeight - 70 : this.canvas.clientHeight;
    const w = Math.max(320, Math.min(this.opts.maxWidth ?? 3840, Math.floor(availW)));
    const h = Math.max(240, Math.min(this.opts.maxHeight ?? 2160, Math.floor(availH)));
    if (w !== this.canvas.width || h !== this.canvas.height) {
      this.canvas.width = w; this.canvas.height = h;
      this.canvas.style.width = w + 'px'; this.canvas.style.height = h + 'px';
    }
    this.setResolution(w, h);
  }

  private async tickStats(): Promise<void> {
    const mode: StreamMode = this.webrtcActive ? 'webrtc' : this.usingBitmapFallback ? 'bitmap' : this.compatAllKeyframes ? 'all-IDR' : 'delta';
    let rtc = '';
    if (this.whep) {
      const i = (await this.whep.inboundVideoStats()) || {};
      rtc = ` | ice:${this.whep.iceState} dc:${this.whep.dcState} pkts:${i.packetsReceived ?? -1} lost:${i.packetsLost ?? -1} recv:${i.framesReceived ?? -1} ${i.frameWidth ?? 0}x${i.frameHeight ?? 0}`;
    }
    this.opts.onStats?.(`${this.clientBuild} | FPS: ${this.fps} | out: ${this.decodedFrameTotal} | ${mode}${rtc}`);
    if (this.webrtcActive && this.decodedFrameTotal === 0 && this.whep) this.setStatus(`Decoding… ice:${this.whep.iceState} dc:${this.whep.dcState}`);
  }

  private tickWatchdog(): void {
    if (this.mode !== 'ws') return; // WHEP recovers via RTCP/ICE, not these heuristics
    const now = performance.now();
    const receiving = this.connected && this.videoMessageTotal > 0 && now - this.lastVideoMessageTime < 2000;
    const submittedNoOutput = receiving && !this.usingBitmapFallback && this.submittedChunkTotal > 0 && this.decodedFrameTotal === 0 && this.decoderConfiguredTime > 0 && now - this.decoderConfiguredTime > 1600;
    if (submittedNoOutput) {
      this.noOutputRecoveryCount++;
      if (this.noOutputRecoveryCount === 1) { this.decoderMode = this.decoderMode === 'avcc' ? 'annexb' : 'avcc'; this.requestFreshKeyframe('Decoder produced no frames — retrying ' + this.decoderMode, true); }
      else this.enableBitmapFallback('Decoder accepted chunks but produced no frames');
      return;
    }
    const stalled = receiving && this.decodedFrameTotal > 0 && !this.waitingForKeyframe && now - this.lastOutputTime > 1500;
    if (stalled) {
      if (!this.compatAllKeyframes && this.decodedFrameTotal <= 2) this.enableCompatibilityStream('Video stalled after initial frame');
      else if (this.compatAllKeyframes && this.decodedFrameTotal <= 2) this.enableBitmapFallback('Video stalled after initial frame');
      else this.requestFreshKeyframe('Video stalled');
    }
  }
}
