namespace Composit

// WebRTC video sender for composit. Reuses the peer/transport/congestion stack
// from ../sfu (Sfu.Server.WebRtcPeer + Sfu.Protocols/Transport/Media) but NOT
// the SFU/room layer: composit is the single media *source* (publisher) and the
// browser is a recvonly subscriber. One UDP socket (ICE-lite, DTLS-SRTP) carries
// all viewers; signaling (SDP offer/answer) rides the existing WS on 9001.
//
// Flow per viewer:
//   browser RTCPeerConnection(recvonly video) -> offer (WS text)
//     -> HandleOffer: new WebRtcPeer, GenerateAnswer -> answer (WS text)
//   browser ICE -> UDP :29951 -> STUN/DTLS handshake -> OnConnected
//   render loop -> SendVideoFrame: Annex B -> RTP (FU-A) -> SRTP -> UDP
//   browser TWCC/REMB -> GccEstimator -> OnBandwidthEstimate -> encoder bitrate
//   browser PLI -> OnPli -> encoder keyframe

open System
open System.Net
open System.Collections.Concurrent
open System.Text.Json.Nodes
open Sfu.Domain
open Sfu.Protocols.Stun
open Sfu.Protocols.Dtls
open Sfu.Transport
open Sfu.Signaling
open Sfu.Server   // WebRtcPeer, PeerConnectionState

/// H.264 Annex B -> RTP payload packetization (RFC 6184): single-NAL when it
/// fits the MTU, FU-A fragmentation otherwise. NVENC emits SPS+PPS before each
/// IDR (repeatSPSPPS), so keyframe access units already carry parameter sets.
module private H264Rtp =
    /// Max RTP *payload* bytes. Kept conservative so the resulting UDP datagram
    /// (payload + ~40B RTP/ext/SRTP + 28B IP/UDP ≈ 940B) traverses constrained
    /// paths (VPN/NAT/tunnels with reduced path-MTU) where ~1160B packets are
    /// silently dropped — which strands the large keyframe while small P-frames
    /// still arrive (NACK can't help: the resends are the same oversized size).
    let MTU = 900

    /// Split an Annex B byte stream into NAL units (start codes stripped).
    let splitNals (data: byte[]) : byte[] list =
        let n = data.Length
        let starts = System.Collections.Generic.List<int>()
        let mutable k = 0
        while k + 2 < n do
            if data.[k] = 0uy && data.[k+1] = 0uy && data.[k+2] = 1uy then
                starts.Add(k + 3)   // index just past the 00 00 01
                k <- k + 3
            else k <- k + 1
        let res = System.Collections.Generic.List<byte[]>()
        for idx in 0 .. starts.Count - 1 do
            let s = starts.[idx]
            let e =
                if idx + 1 < starts.Count then
                    // next NAL's start code begins at (start-3); a leading 0x00
                    // means it was a 4-byte (00 00 00 01) code — trim it too.
                    let mutable cut = starts.[idx + 1] - 3
                    if cut - 1 >= s && data.[cut - 1] = 0uy then cut <- cut - 1
                    cut
                else n
            if e > s then res.Add(data.[s .. e - 1])
        List.ofSeq res

    /// Packetize one access unit into ordered RTP payloads; the bool flags the
    /// final packet of the access unit (RTP marker bit).
    let packetize (data: byte[]) : (byte[] * bool) list =
        let pkts = System.Collections.Generic.List<byte[]>()
        for nal in splitNals data do
            if nal.Length = 0 then ()
            elif nal.Length <= MTU then pkts.Add(nal)
            else
                let nalHeader = nal.[0]
                let fuIndicator = (nalHeader &&& 0xE0uy) ||| 28uy
                let nalType = nalHeader &&& 0x1Fuy
                let body = nal.[1..]
                let chunk = MTU - 2
                let mutable off = 0
                while off < body.Length do
                    let len = min chunk (body.Length - off)
                    let isFirst = off = 0
                    let isLast = off + len >= body.Length
                    let fuHeader =
                        (if isFirst then 0x80uy else 0uy) |||
                        (if isLast then 0x40uy else 0uy) ||| nalType
                    let p = Array.zeroCreate (2 + len)
                    p.[0] <- fuIndicator
                    p.[1] <- fuHeader
                    Array.blit body off p 2 len
                    pkts.Add(p)
                    off <- off + len
        let count = pkts.Count
        [ for i in 0 .. count - 1 -> pkts.[i], (i = count - 1) ]

    /// Build a serialized RTP packet (header bytes valid; seq/ts/ssrc are dummy
    /// and get rewritten by the peer's SRTP send path). When the peer negotiated
    /// transport-cc we include a placeholder one-byte 0xBEDE extension element so
    /// SrtpPacket.rewriteAndEncryptTwcc can stamp the transport sequence number.
    let buildRtpPacket (pt: int) (marker: bool) (twccId: int option) (payload: byte[]) : RtpPacket =
        let extData = twccId |> Option.map (fun id -> [| byte ((id <<< 4) ||| 0x01); 0uy; 0uy; 0uy |])
        let header : RtpHeader =
            { Version = 2uy; Padding = false; Extension = Option.isSome extData; CsrcCount = 0uy
              Marker = marker; PayloadType = PayloadType.Create (byte pt)
              SequenceNumber = 0us; Timestamp = 0u; Ssrc = Ssrc.Create 0u; Csrcs = [||]
              ExtensionProfile = (if Option.isSome extData then Some 0xBEDEus else None)
              ExtensionData = extData }
        let hdrBuf = Array.zeroCreate 64
        let hdrLen = RtpHeader.serialize header (hdrBuf.AsSpan())
        let raw = Array.zeroCreate (hdrLen + payload.Length)
        Array.blit hdrBuf 0 raw 0 hdrLen
        Array.blit payload 0 raw hdrLen payload.Length
        { Header = header
          Payload = ReadOnlyMemory(raw, hdrLen, payload.Length)
          RawData = ReadOnlyMemory(raw) }

/// Per-viewer send state. SSRC/seq are the stable outbound series for this peer.
type private PeerState =
    { Peer: WebRtcPeer
      Ssrc: Ssrc
      mutable Seq: uint16
      mutable Pt: int
      AudioSsrc: Ssrc            // Opus audio track (separate SSRC/seq from video)
      mutable AudioSeq: uint16
      mutable AudioPt: int
      mutable Started: bool      // true once this peer has been sent an IDR access unit
      mutable EstimateBps: int } // latest downlink estimate (TWCC/REMB), 0 = unknown

module private WebRtcNet =
    let firstIPv4 () =
        try
            System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName())
            |> Array.tryFind (fun a -> a.AddressFamily = Sockets.AddressFamily.InterNetwork)
            |> Option.map (fun a -> a.ToString())
            |> Option.defaultValue "127.0.0.1"
        with _ -> "127.0.0.1"

    let localIPv4Addresses () : string list =
        try
            System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            |> Array.filter (fun ni -> ni.OperationalStatus = System.Net.NetworkInformation.OperationalStatus.Up)
            |> Array.collect (fun ni -> ni.GetIPProperties().UnicastAddresses |> Seq.toArray)
            |> Array.map (fun ua -> ua.Address)
            |> Array.filter (fun a -> a.AddressFamily = Sockets.AddressFamily.InterNetwork && not (IPAddress.IsLoopback a))
            |> Array.map (fun a -> a.ToString())
            |> Array.distinct |> Array.toList
        with _ -> []

/// Standalone WebRTC video sender. `udpPort` is the ICE/media port (must be
/// reachable — forwarded for external viewers). `publicIp` is advertised as an
/// extra host candidate so off-LAN browsers can reach the forwarded port.
type WebRtcSender(udpPort: int, publicIp: string option, ?serverIpOverride: string) as this =
    let cert = DtlsCertificate.generateSelfSigned()
    let serverIp = defaultArg serverIpOverride (WebRtcNet.firstIPv4 ())
    // Bind to our advertised LAN IP so every reply egresses from a single,
    // source-consistent address (multi-homed ICE correctness, RFC 8445 §7.2.5).
    // NAT-forwarded external packets arrive on this same interface; replies are
    // SNAT'd back to the public IP, so the public candidate stays consistent too.
    let bindAddr =
        match IPAddress.TryParse serverIp with
        | true, ip when List.contains serverIp (WebRtcNet.localIPv4Addresses ()) -> ip
        | _ -> IPAddress.Any
    let transport =
        new UdpTransport({ UdpTransportConfig.defaultConfig udpPort with BindAddress = bindAddr })
    let peers = ConcurrentDictionary<string, PeerState>()       // key: peer LocalUfrag
    let endpointToUfrag = ConcurrentDictionary<IPEndPoint, string>()
    let rnd = Random()
    let sw = System.Diagnostics.Stopwatch.StartNew()
    // Set when a viewer's DataChannel opens, so the render loop re-sends the
    // current cursor to it (mirrors WsServer.ConsumeCursorResend for WHEP viewers).
    let mutable cursorResendNeeded = false

    /// Drive the encoder bitrate to the slowest viewer's estimate (single shared
    /// stream, so the min governs). No-op until any estimate has arrived.
    let updateBitrate () =
        let ests = [ for kv in peers do if kv.Value.EstimateBps > 0 then yield kv.Value.EstimateBps ]
        match ests with
        | [] -> ()
        | xs -> this.SetBitrate (List.min xs)

    /// Signal our outbound SSRC in the answer's video section. With BUNDLE +
    /// rtcp-mux and a recvonly transceiver, Chrome drops incoming RTP whose SSRC
    /// it can't map to an m-line; an SFU subscriber relies on the MID header
    /// extension for this, but as a fixed-SSRC sender it's simpler (and robust)
    /// to advertise a=ssrc/msid up front so the demuxer binds it immediately.
    let addSenderSsrc (sdp: string) (videoSsrc: uint32) (audioSsrc: uint32) : string =
        let lines = sdp.Replace("\r\n", "\n").TrimEnd('\n').Split('\n')
        let sb = System.Text.StringBuilder()
        let extraFor (track: string) (ssrc: uint32) =
            [ sprintf "a=msid:composit composit-%s" track
              sprintf "a=ssrc:%u cname:composit" ssrc
              sprintf "a=ssrc:%u msid:composit composit-%s" ssrc track ]
        let emit (xs: string list) = for e in xs do sb.Append(e).Append("\r\n") |> ignore
        // Emit a=msid/a=ssrc just before the NEXT m= line (i.e. at the end of the
        // current media section), for both video and audio tracks.
        let mutable cur = ""
        let flush () =
            if cur = "video" then emit (extraFor "video" videoSsrc)
            elif cur = "audio" then emit (extraFor "audio" audioSsrc)
        for line in lines do
            if line.StartsWith("m=") then
                flush ()
                cur <- if line.StartsWith("m=video") then "video" elif line.StartsWith("m=audio") then "audio" else ""
            sb.Append(line).Append("\r\n") |> ignore
        flush ()
        sb.ToString()

    /// Rewrite the chosen pt's fmtp so the answer advertises the profile-level-id
    /// composit ACTUALLY sends (NVENC Main @ 1080p = 4d402a). The browser then
    /// configures its (possibly hardware) decoder for exactly that, instead of
    /// the lower level the offer listed — eliminating profile/level drops.
    let forceProfile (sdp: string) (pt: int) (pli: string) : string =
        let lines = sdp.Replace("\r\n", "\n").TrimEnd('\n').Split('\n')
        let prefix = sprintf "a=fmtp:%d " pt
        let sb = System.Text.StringBuilder()
        for line in lines do
            if line.StartsWith(prefix) then
                sb.Append(prefix).Append(sprintf "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=%s" pli).Append("\r\n") |> ignore
            else sb.Append(line).Append("\r\n") |> ignore
        sb.ToString()

    /// Choose the H.264 payload type to send with. Prefer packetization-mode=1,
    /// and among those a High-profile (profile-level-id=64..) entry to match
    /// NVENC's High-profile stream; fall back to any H.264 PT.
    let pickH264Pt (parsed: ParsedSdp) : int =
        match parsed.MediaSections |> List.tryFind (fun m -> m.Kind = Video) with
        | None -> 96
        | Some m ->
            let isH264 pt =
                match Map.tryFind pt m.RtpMaps with
                | Some (codec, _) -> codec.ToUpperInvariant().StartsWith("H264")
                | None -> false
            let fmtp pt = Map.tryFind pt m.Fmtps |> Option.defaultValue ""
            let h264 = m.PayloadTypes |> List.filter isH264
            let pktMode1 = h264 |> List.filter (fun pt -> (fmtp pt).Contains("packetization-mode=1"))
            // NVENC emits MAIN profile (profile_idc 0x4d). A hardware decoder is
            // configured from the negotiated profile-level-id, so we MUST pick a
            // Main pt — picking Constrained-Baseline (42xxxx) makes strict HW
            // decoders drop our Main stream (frames received but never decoded).
            let byProfile pfx = pktMode1 |> List.filter (fun pt -> (fmtp pt).Contains("profile-level-id=" + pfx))
            match (byProfile "4d") @ (byProfile "64") @ pktMode1 @ h264 with
            | p :: _ -> p
            | [] -> 96

    /// Choose the Opus payload type from the offer's m=audio (default 111).
    let pickOpusPt (parsed: ParsedSdp) : int =
        match parsed.MediaSections |> List.tryFind (fun m -> m.Kind = Audio) with
        | None -> 111
        | Some m ->
            let isOpus pt =
                match Map.tryFind pt m.RtpMaps with
                | Some (codec, _) -> codec.ToUpperInvariant().StartsWith("OPUS")
                | None -> false
            match m.PayloadTypes |> List.filter isOpus with
            | p :: _ -> p
            | [] -> (match m.PayloadTypes with p :: _ -> p | [] -> 111)

    // --- transport mux handlers (no SFU/room logic) ---

    let peerByEndpoint (ep: IPEndPoint) =
        match endpointToUfrag.TryGetValue ep with
        | true, uf ->
            match peers.TryGetValue uf with
            | true, ps -> Some ps.Peer
            | _ -> None
        | _ -> None

    let handleStun (data: byte[]) (ep: IPEndPoint) : Async<byte[] option> = async {
        match peerByEndpoint ep with
        | Some peer -> return peer.RespondToStun(data, ep)
        | None ->
            // First binding request from this endpoint: map it to the peer whose
            // local ufrag is the first half of the STUN USERNAME (ourUfrag:theirUfrag).
            match StunMessage.parse (data.AsSpan()) with
            | Result.Ok msg ->
                match StunMessage.getUsername msg with
                | Some username ->
                    let localUf = username.Split(':').[0]
                    match peers.TryGetValue localUf with
                    | true, ps ->
                        ps.Peer.SetRemoteEndpoint ep
                        endpointToUfrag.TryAdd(ep, localUf) |> ignore
                        return ps.Peer.RespondToStun(data, ep)
                    | _ -> return None
                | None -> return None
            | Result.Error _ -> return None
    }

    let handleDtls (data: byte[]) (ep: IPEndPoint) : Async<unit> = async {
        match peerByEndpoint ep with
        | Some peer -> peer.HandleDtls(data)
        | None -> ()
    }
    let handleSrtp (data: byte[]) (ep: IPEndPoint) : Async<unit> = async {
        match peerByEndpoint ep with
        | Some peer -> do! peer.HandleSrtp(data)
        | None -> ()
    }
    let handleSrtcp (data: byte[]) (ep: IPEndPoint) : Async<unit> = async {
        match peerByEndpoint ep with
        | Some peer -> do! peer.HandleSrtcp(data)
        | None -> ()
    }

    let muxHandler =
        { OnStun = handleStun; OnDtls = handleDtls; OnSrtp = handleSrtp; OnSrtcp = handleSrtcp }
    let mux = new TransportMux(transport, muxHandler)

    /// Set by Program.fs once the encoder exists: drive its target bitrate (bps).
    member val SetBitrate : int -> unit = ignore with get, set
    /// Set by Program.fs: ask the encoder for an IDR (new viewer / inbound PLI).
    member val RequestKeyframe : unit -> unit = ignore with get, set
    /// Set by Program.fs: inbound input bytes from a viewer's DataChannel
    /// (same wire format as the WS input frames) to feed the input queue.
    member val OnInput : byte[] -> unit = ignore with get, set

    member _.ServerIp = serverIp
    member _.Port = udpPort

    /// True (once) if a viewer's DataChannel opened since the last call — the
    /// render loop resets cursor dedup so the current cursor is re-sent.
    member _.ConsumeCursorResend() =
        if cursorResendNeeded then cursorResendNeeded <- false; true else false

    /// Start listening for ICE/DTLS/SRTP on the UDP port.
    member _.Start() =
        mux.Start()
        printfn "[webrtc] media on %s:%d (advertise %s%s)" (bindAddr.ToString()) udpPort serverIp
            (match publicIp with Some ip -> sprintf " + %s" ip | None -> "")

    /// Handle a raw SDP offer (WHEP body); returns the raw SDP answer or None.
    /// Each call creates a fresh peer (a new viewer / renegotiation).
    member this.HandleOfferSdp(offerSdp: string) : string option =
        try
            let peer = WebRtcPeer(Guid.NewGuid().ToString("N"), transport, cert)
            let ps =
                { Peer = peer
                  Ssrc = Ssrc.Create (uint32 (rnd.Next(1, Int32.MaxValue)))
                  Seq = uint16 (rnd.Next(0, 65536))
                  Pt = 0
                  AudioSsrc = Ssrc.Create (uint32 (rnd.Next(1, Int32.MaxValue)))
                  AudioSeq = uint16 (rnd.Next(0, 65536))
                  AudioPt = 111            // Opus default; refine from the offer's m=audio
                  Started = false
                  EstimateBps = 0 }
            peer.OnConnected <- (fun _send -> async {
                printfn "[webrtc] viewer connected (%s)" peer.LocalUfrag
                this.RequestKeyframe() })
            peer.OnPli <- (fun _ -> async { this.RequestKeyframe() })
            peer.OnBandwidthEstimate <- (fun bps -> async {
                ps.EstimateBps <- int bps
                updateBitrate () })
            peer.OnRemb <- (fun remb -> async {
                ps.EstimateBps <- int remb.Bitrate
                updateBitrate () })
            // Input rides the DataChannel (same wire format as the old WS input frames).
            peer.OnDataChannelOpen <- (fun label ->
                printfn "[webrtc] datachannel open: %s (%s)" label peer.LocalUfrag
                cursorResendNeeded <- true)
            peer.OnDataChannelMessage <- (fun (data, _isBinary) -> this.OnInput data)
            let parsedOffer = SdpCodec.parse offerSdp
            ps.Pt <- pickH264Pt parsedOffer
            ps.AudioPt <- pickOpusPt parsedOffer
            peers.[peer.LocalUfrag] <- ps
            let extra =
                match publicIp with
                | Some ip when ip <> serverIp -> [ ip, udpPort ]
                | _ -> []
            let answer =
                forceProfile (addSenderSsrc (peer.GenerateAnswer(offerSdp, serverIp, udpPort, extra, None)) ps.Ssrc.Value ps.AudioSsrc.Value) ps.Pt "4d402a"
            printfn "[webrtc] answered offer; pt=%d ssrc=%u" ps.Pt ps.Ssrc.Value
            Some answer
        with ex ->
            printfn "[webrtc] signaling error: %s" ex.Message
            None

    /// Handle a JSON {type:offer,sdp} message (WS signaling); returns JSON answer.
    member this.HandleSignal(text: string) : string option =
        try
            let node = JsonNode.Parse(text)
            let kind = match node.["type"] with null -> "" | v -> v.GetValue<string>()
            if kind <> "offer" then None
            else
                match this.HandleOfferSdp(node.["sdp"].GetValue<string>()) with
                | Some answer ->
                    Some (let o = JsonObject() in o.["type"] <- JsonValue.Create("answer"); o.["sdp"] <- JsonValue.Create(answer); o.ToJsonString())
                | None -> None
        with ex ->
            printfn "[webrtc] signaling error: %s" ex.Message
            None

    /// Push raw cursor bytes (WS cursor wire format: 0x01 shape / 0x04 image) to
    /// every connected viewer's DataChannel.
    member _.SendCursor(bytes: byte[]) =
        for kv in peers do
            let ps = kv.Value
            if ps.Peer.State = PeerConnectionState.Connected && ps.Peer.HasDataChannel then
                try ps.Peer.SendDataChannel(bytes, true) with _ -> ()

    /// Cursor shape update over the DataChannel — wire format matches the WS path
    /// ([0x01, shape]) so the browser handler is shared.
    member this.SendCursorShape(shape: byte) = this.SendCursor [| 0x01uy; shape |]

    /// Custom cursor image over the DataChannel — [0x04, w,h,hotX,hotY (u16le), RGBA].
    member this.SendCursorImage(width: int, height: int, hotX: int, hotY: int, rgba: byte[]) =
        let msg = Array.zeroCreate<byte> (9 + rgba.Length)
        msg.[0] <- 0x04uy
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(1, 2), uint16 width)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(3, 2), uint16 height)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(5, 2), uint16 hotX)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(7, 2), uint16 hotY)
        if rgba.Length > 0 then Array.blit rgba 0 msg 9 rgba.Length
        this.SendCursor msg

    /// Packetize and send one encoded access unit to every connected viewer.
    /// A viewer is not sent anything until its first IDR (keyframe-first), so its
    /// decoder always starts on a parameter-set + IDR boundary.
    member _.SendVideoFrame(annexB: byte[], isKeyframe: bool) =
        if annexB.Length = 0 || peers.IsEmpty then () else
        let ts90 = uint32 (int64 (sw.Elapsed.TotalSeconds * 90000.0) &&& 0xFFFFFFFFL)
        let now = DateTimeOffset.UtcNow
        let reap (key: string) (ps: PeerState) =
            peers.TryRemove(key) |> ignore
            match ps.Peer.RemoteEndpoint with
            | Some ep -> endpointToUfrag.TryRemove(ep) |> ignore
            | None -> ()
            try ps.Peer.Close() with _ -> ()
        for kv in peers do
            let ps = kv.Value
            // ICE-lite never expires a peer on its own, so a closed/refreshed
            // browser would otherwise linger forever. A live viewer keeps
            // LastActivity fresh via ICE consent + RTCP; a dead one goes silent.
            let stale = (now - ps.Peer.LastActivity).TotalSeconds > 12.0
            let deadState =
                match ps.Peer.State with
                | PeerConnectionState.Failed | PeerConnectionState.Closed | PeerConnectionState.Disconnected -> true
                | _ -> false
            if stale || deadState then
                reap kv.Key ps
            elif ps.Peer.State = PeerConnectionState.Connected then
                if isKeyframe then ps.Started <- true
                if ps.Started then
                    // Isolate per-viewer send failures: one bad/dead endpoint must
                    // not abort delivery to the others in this iteration.
                    try
                        let twccId = ps.Peer.TwccExtId
                        for (payload, marker) in H264Rtp.packetize annexB do
                            let pkt = H264Rtp.buildRtpPacket ps.Pt marker twccId payload
                            ps.Peer.SendRtp(pkt, ps.Ssrc, ps.Seq, ts90, MediaKind.Video)
                            ps.Seq <- ps.Seq + 1us
                    with _ -> ()

    /// Send one Opus frame to every connected viewer as an audio RTP packet
    /// (one Opus frame per packet). Only actually delivered once the negotiated
    /// SDP includes an audio m-line — the SDP-answer audio track (../sfu) + a
    /// web-client audio transceiver are the remaining browser-validated step.
    member _.SendAudioFrame(opus: byte[]) =
        if opus.Length = 0 || peers.IsEmpty then () else
        let ts48 = uint32 (int64 (sw.Elapsed.TotalSeconds * 48000.0) &&& 0xFFFFFFFFL)
        for kv in peers do
            let ps = kv.Value
            if ps.Peer.State = PeerConnectionState.Connected then
                try
                    let pkt = H264Rtp.buildRtpPacket ps.AudioPt false ps.Peer.TwccExtId opus
                    ps.Peer.SendRtp(pkt, ps.AudioSsrc, ps.AudioSeq, ts48, MediaKind.Audio)
                    ps.AudioSeq <- ps.AudioSeq + 1us
                with _ -> ()

    /// True if any viewer has a live WebRTC connection (used to gate keyframe logic).
    member _.HasConnectedViewer =
        peers |> Seq.exists (fun kv -> kv.Value.Peer.State = PeerConnectionState.Connected)
