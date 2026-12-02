/// Lightweight WebSocket server for web-based remote desktop clients.
/// Serves the web client HTML and bridges video/input over WebSocket binary frames.
module Composit.WebSocketServer

open System
open System.Buffers.Binary
open System.IO
open System.Net
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Threading
open Composit.RemoteDesktop
open Composit.Streaming

// ============================================================================
// WebSocket Frame Handling
// ============================================================================

module private WsFrame =
    /// WebSocket opcodes
    let [<Literal>] OpText = 0x01uy
    let [<Literal>] OpBinary = 0x02uy
    let [<Literal>] OpClose = 0x08uy
    let [<Literal>] OpPing = 0x09uy
    let [<Literal>] OpPong = 0x0Auy

    /// Build a WebSocket frame (server→client, no masking)
    let buildFrame (opcode: byte) (payload: byte[]) (payloadOffset: int) (payloadLen: int) : byte[] =
        let headerLen =
            if payloadLen < 126 then 2
            elif payloadLen < 65536 then 4
            else 10
        let frame = Array.zeroCreate (headerLen + payloadLen)
        frame.[0] <- 0x80uy ||| opcode // FIN + opcode
        if payloadLen < 126 then
            frame.[1] <- byte payloadLen
        elif payloadLen < 65536 then
            frame.[1] <- 126uy
            frame.[2] <- byte (payloadLen >>> 8)
            frame.[3] <- byte payloadLen
        else
            frame.[1] <- 127uy
            let len64 = int64 payloadLen
            for i in 0..7 do
                frame.[2 + i] <- byte (len64 >>> (56 - i * 8))
        Buffer.BlockCopy(payload, payloadOffset, frame, headerLen, payloadLen)
        frame

    /// Read a WebSocket frame from a stream. Returns (opcode, payload) or None on error.
    let readFrame (stream: Stream) : (byte * byte[]) option =
        let readExact (buf: byte[]) offset count =
            let mutable total = 0
            let mutable closed = false
            while total < count && not closed do
                let r = stream.Read(buf, offset + total, count - total)
                if r <= 0 then closed <- true
                else total <- total + r
            not closed
        try
            let header = Array.zeroCreate 2
            if not (readExact header 0 2) then None
            else
                let opcode = header.[0] &&& 0x0Fuy
                let masked = (header.[1] &&& 0x80uy) <> 0uy
                let mutable payloadLen = int64 (header.[1] &&& 0x7Fuy)

                if payloadLen = 126L then
                    let ext = Array.zeroCreate 2
                    if not (readExact ext 0 2) then None
                    else
                        payloadLen <- int64 ((int ext.[0] <<< 8) ||| int ext.[1])
                        Some ()
                elif payloadLen = 127L then
                    let ext = Array.zeroCreate 8
                    if not (readExact ext 0 8) then None
                    else
                        payloadLen <- 0L
                        for i in 0..7 do
                            payloadLen <- payloadLen ||| (int64 ext.[i] <<< (56 - i * 8))
                        Some ()
                else Some ()
                |> Option.bind (fun () ->
                    let maskKey =
                        if masked then
                            let mk = Array.zeroCreate 4
                            if not (readExact mk 0 4) then None
                            else Some mk
                        else Some Array.empty

                    maskKey |> Option.bind (fun mask ->
                        let payload = Array.zeroCreate (int payloadLen)
                        if payload.Length > 0 then
                            if not (readExact payload 0 payload.Length) then None
                            else
                                if masked && mask.Length = 4 then
                                    for i in 0..payload.Length-1 do
                                        payload.[i] <- payload.[i] ^^^ mask.[i % 4]
                                Some (opcode, payload)
                        else
                            Some (opcode, payload)))
        with _ -> None

// ============================================================================
// WebSocket Client
// ============================================================================

/// Bounded, ordered per-viewer output. The writer never holds its queue lock during I/O.
type OutboundWriter(stream: Stream, close: unit -> unit, requestKeyframe: unit -> unit,
                    maxFrames: int, maxBytes: int) as this =
    let gate = obj()
    let queue = System.Collections.Generic.Queue<byte[]>()
    let mutable bytes = 0
    let mutable count = 0
    let mutable active = true
    let mutable writing = false
    let mutable hasKeyframe = false

    let rec drain () =
        let next =
            lock gate (fun () ->
                if active && queue.Count > 0 then Some (queue.Dequeue())
                else
                    writing <- false
                    None)
        match next with
        | None -> ()
        | Some frame ->
            try
                stream.Write(frame, 0, frame.Length)
                lock gate (fun () ->
                    bytes <- bytes - frame.Length
                    count <- count - 1)
                drain ()
            with _ -> this.Stop()

    member _.PendingFrames = lock gate (fun () -> count)
    member _.Active = lock gate (fun () -> active)

    member _.Stop() =
        let shouldClose =
            lock gate (fun () ->
                if not active then false
                else
                    active <- false
                    queue.Clear()
                    true)
        if shouldClose then
            ThreadPool.QueueUserWorkItem(fun _ -> try close() with _ -> ()) |> ignore

    /// Video drops invalidate subsequent delta frames until a new IDR is queued.
    member _.Enqueue(frame: byte[], video: bool, keyframe: bool) =
        let mutable request = false
        let mutable stop = false
        lock gate (fun () ->
            if active then
                if video && not keyframe && not hasKeyframe then ()
                elif count >= maxFrames || frame.Length > maxBytes - bytes then
                    if video && frame.Length <= maxBytes then
                        hasKeyframe <- false
                        request <- true
                    else
                        // Control messages cannot be silently lost; an oversized video
                        // frame can never fit and cannot recover by requesting another IDR.
                        stop <- true
                else
                    if video && keyframe then hasKeyframe <- true
                    queue.Enqueue(frame)
                    count <- count + 1
                    bytes <- bytes + frame.Length
                    if not writing then
                        writing <- true
                        ThreadPool.QueueUserWorkItem(fun _ -> drain()) |> ignore)
        if request then requestKeyframe()
        if stop then this.Stop()

    member _.ResetVideo() =
        lock gate (fun () -> hasKeyframe <- false)

// ============================================================================
// WebSocket Client
// ============================================================================

type private WsClient = {
    Socket: TcpClient
    Stream: Stream
    Writer: OutboundWriter
    mutable AllKeyframes: bool
    mutable BitmapFallback: bool
    mutable KeyframeRequestWindowStart: int64
    mutable KeyframeRequestCount: int
    /// Set once this client negotiates WebRTC (sent an SDP offer over the WS).
    /// The WS then carries only signaling/input for it — video goes over RTP, so
    /// SendFrame skips it to avoid double-sending the H.264 elementary stream.
    mutable WebRtc: bool
}

// ============================================================================
// WebSocket Server
// ============================================================================

type WsServer(port: int, webContent: string) =
    let listener =
        let l = TcpListener(IPAddress.Any, port)
        l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true)
        l
    let clients = System.Collections.Concurrent.ConcurrentBag<WsClient>()
    let connections = System.Collections.Concurrent.ConcurrentDictionary<TcpClient, byte>()
    let inputQueue = System.Collections.Concurrent.ConcurrentQueue<InputMessage>()
    let mutable running = false
    let mutable acceptThread: Thread option = None
    let mutable keyframeNeeded = 0
    let requestKeyframe () = Interlocked.Exchange(&keyframeNeeded, 1) |> ignore
    let mutable cursorResendNeeded = false
    /// WebRTC signaling hook: given an inbound text message (JSON SDP offer),
    /// returns an optional reply (JSON answer). Wired by Program.fs to the
    /// WebRtcSender. Default no-op so the WS works without WebRTC.
    let mutable onSignal : string -> string option = fun _ -> None
    /// WHEP hook: given a raw SDP offer (POST body), returns the raw SDP answer.
    /// Wired by Program.fs to the WebRtcSender. Lets the desktop viewer negotiate
    /// WebRTC over a single HTTP POST (no WebSocket) — input/cursor then ride a
    /// DataChannel and video rides RTP.
    let mutable onWhep : string -> string option = fun _ -> None

    // WebSocket handshake magic GUID (RFC 6455)
    static let wsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"

    /// Compute the Sec-WebSocket-Accept value
    static let computeAcceptKey (clientKey: string) =
        let combined = clientKey.Trim() + wsGuid
        let hash = SHA1.HashData(Encoding.UTF8.GetBytes(combined))
        Convert.ToBase64String(hash)

    /// Read HTTP headers from stream, buffering until \r\n\r\n is found.
    /// Returns (headerString, trailingBodyBytes) since the read may consume body data too.
    let readHttpHeaders (stream: Stream) =
        let buf = Array.zeroCreate 8192
        let mutable totalRead = 0
        let mutable found = false
        while not found && totalRead < buf.Length do
            let r = stream.Read(buf, totalRead, buf.Length - totalRead)
            if r <= 0 then
                found <- true
            else
                totalRead <- totalRead + r
                let str = Encoding.UTF8.GetString(buf, 0, totalRead)
                if str.Contains("\r\n\r\n") then
                    found <- true
        // Split at \r\n\r\n boundary - anything after is body data
        let allBytes = buf.[0..totalRead-1]
        let sep = Encoding.UTF8.GetBytes("\r\n\r\n")
        let mutable sepIdx = -1
        for i in 0..totalRead - sep.Length do
            if sepIdx = -1 && allBytes.[i] = sep.[0] && allBytes.[i+1] = sep.[1] && allBytes.[i+2] = sep.[2] && allBytes.[i+3] = sep.[3] then
                sepIdx <- i
        if sepIdx >= 0 then
            let headerStr = Encoding.UTF8.GetString(allBytes, 0, sepIdx + 4)
            let bodyStart = sepIdx + 4
            let trailing = allBytes.[bodyStart..totalRead-1]
            (headerStr, trailing)
        else
            (Encoding.UTF8.GetString(buf, 0, totalRead), Array.empty)

    /// Access token: a request must carry ?token=<secret> matching the secret in
    /// $HOME/.compositor.token (the session's container/desktop credential). Read fresh each
    /// time so it can be created/rotated without restarting. No file/empty -> deny (fail closed).
    let accessTokenPath =
        let home =
            match System.Environment.GetEnvironmentVariable "HOME" with
            | null | "" -> System.Environment.GetFolderPath System.Environment.SpecialFolder.UserProfile
            | h -> h
        System.IO.Path.Combine(home, ".compositor.token")

    let isAuthorized (requestTarget: string) =
        let expected = try (System.IO.File.ReadAllText accessTokenPath).Trim() with _ -> ""
        if expected = "" then false
        else
            let qi = requestTarget.IndexOf('?')
            let query = if qi >= 0 then requestTarget.Substring(qi + 1) else ""
            query.Split('&') |> Array.exists (fun kv -> kv.StartsWith("token=") && kv.Substring(6) = expected)

    /// Compare a token presented in the WebSocket auth frame against the secret file.
    let tokenMatches (provided: string) =
        let expected = try (System.IO.File.ReadAllText accessTokenPath).Trim() with _ -> ""
        expected <> "" && provided = expected

    /// Handle HTTP request and potentially upgrade to WebSocket
    let rec handleConnection (tcp: TcpClient) =
        tcp.NoDelay <- true
        let stream = tcp.GetStream() :> Stream

        try
            let (request, trailingBody) = readHttpHeaders stream
            let lines = request.Split([| "\r\n" |], StringSplitOptions.None)

            if lines.Length < 1 then ()
            else
                let requestLine = lines.[0]
                let requestParts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                let requestTarget = if requestParts.Length >= 2 then requestParts.[1] else "/"
                let requestPath = requestTarget.Split([| '?' |], 2).[0]

                let isUpgrade =
                    lines |> Array.exists (fun l ->
                        l.StartsWith("Upgrade:", StringComparison.OrdinalIgnoreCase) &&
                        l.Contains("websocket", StringComparison.OrdinalIgnoreCase))

                let wsKey =
                    lines |> Array.tryPick (fun l ->
                        if l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase) then
                            Some (l.Substring(l.IndexOf(':') + 1).Trim())
                        else None)

                // Handshake auth: a proxy (Wand/YARP) that can't inject a payload frame may
                // instead set X-Composit-Token on the upgrade request. If it matches, the
                // client is pre-authenticated and skips the [0xFA,...] first-frame handshake.
                let preAuthed =
                    lines |> Array.tryPick (fun l ->
                        if l.StartsWith("X-Composit-Token:", StringComparison.OrdinalIgnoreCase) then
                            Some (l.Substring(l.IndexOf(':') + 1).Trim())
                        else None)
                    |> Option.map tokenMatches |> Option.defaultValue false

                if isUpgrade && wsKey.IsSome && requestPath.EndsWith("/ws", StringComparison.OrdinalIgnoreCase) then
                    let acceptKey = computeAcceptKey wsKey.Value
                    // Echo the "composit" subprotocol if offered (the SPA viewer offers it
                    // alongside its ticket; strict browsers fail if the server selects none).
                    let protoLine =
                        if lines |> Array.exists (fun l ->
                            l.StartsWith("Sec-WebSocket-Protocol:", StringComparison.OrdinalIgnoreCase) &&
                            l.Contains("composit", StringComparison.OrdinalIgnoreCase))
                        then "Sec-WebSocket-Protocol: composit\r\n" else ""
                    let response = sprintf "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: %s\r\n%s\r\n" acceptKey protoLine
                    let responseBytes = Encoding.UTF8.GetBytes(response)
                    stream.Write(responseBytes, 0, responseBytes.Length)
                    stream.Flush()

                    tcp.SendTimeout <- 1000
                    let writer = OutboundWriter(stream, (fun () -> tcp.Close()), requestKeyframe, 8, 64 * 1024 * 1024)
                    let client = {
                        Socket = tcp
                        Stream = stream
                        Writer = writer
                        AllKeyframes = false
                        BitmapFallback = false
                        KeyframeRequestWindowStart = 0L
                        KeyframeRequestCount = 0
                        WebRtc = false
                    }
                    // NB: not added to the broadcast list yet — handleWsClient does that
                    // only after the first frame authenticates (so no video leaks pre-auth).
                    handleWsClient client preAuthed

                elif requestLine.StartsWith("POST ") && requestPath = "/input" && not (isAuthorized requestTarget) then
                    let response = "HTTP/1.1 401 Unauthorized\r\nConnection: close\r\n\r\n"
                    let responseBytes = Encoding.UTF8.GetBytes(response)
                    (try stream.Write(responseBytes, 0, responseBytes.Length) with _ -> ())
                    tcp.Close()

                elif requestLine.StartsWith("POST ") && requestPath = "/input" then
                    // Read Content-Length header
                    let contentLength =
                        lines |> Array.tryPick (fun l ->
                            if l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) then
                                Some (int (l.Substring(l.IndexOf(':') + 1).Trim()))
                            else None)
                        |> Option.defaultValue 0
                    if contentLength > 0 && contentLength < 65536 then
                        // Use trailing bytes from header read, then read remainder from stream
                        let body = Array.zeroCreate contentLength
                        let alreadyHave = min trailingBody.Length contentLength
                        if alreadyHave > 0 then
                            Buffer.BlockCopy(trailingBody, 0, body, 0, alreadyHave)
                        let mutable total = alreadyHave
                        while total < contentLength do
                            let r = stream.Read(body, total, contentLength - total)
                            if r <= 0 then total <- contentLength
                            else total <- total + r
                        // Parse as sequence of input messages (each prefixed by 1-byte length)
                        let mutable off = 0
                        while off < contentLength do
                            let msgLen = int body.[off]
                            off <- off + 1
                            if msgLen > 0 && off + msgLen <= contentLength then
                                let msgData = body.[off..off+msgLen-1]
                                match parseInputMessage msgData msgData.Length with
                                | Some msg -> inputQueue.Enqueue(msg)
                                | None -> ()
                                off <- off + msgLen
                            else off <- contentLength
                    let response = "HTTP/1.1 200 OK\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    let responseBytes = Encoding.UTF8.GetBytes(response)
                    stream.Write(responseBytes, 0, responseBytes.Length)
                    tcp.Close()

                elif requestLine.StartsWith("OPTIONS ") && (requestPath = "/whep") then
                    // CORS preflight for the WHEP endpoint.
                    let response = "HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: POST\r\nAccess-Control-Allow-Headers: Content-Type, X-Composit-Token, Authorization\r\nAccess-Control-Max-Age: 86400\r\nConnection: close\r\n\r\n"
                    let responseBytes = Encoding.UTF8.GetBytes(response)
                    stream.Write(responseBytes, 0, responseBytes.Length)
                    tcp.Close()

                elif requestLine.StartsWith("POST ") && requestPath = "/whep" then
                    // WHEP signaling: POST an SDP offer, get the SDP answer (201).
                    // Authed by the X-Composit-Token header (Wand injects it) or a
                    // ?token= query param (direct/loopback).
                    if not (preAuthed || isAuthorized requestTarget) then
                        let response = "HTTP/1.1 401 Unauthorized\r\nConnection: close\r\n\r\n"
                        let responseBytes = Encoding.UTF8.GetBytes(response)
                        (try stream.Write(responseBytes, 0, responseBytes.Length) with _ -> ())
                        tcp.Close()
                    else
                        let contentLength =
                            lines |> Array.tryPick (fun l ->
                                if l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) then
                                    Some (int (l.Substring(l.IndexOf(':') + 1).Trim()))
                                else None)
                            |> Option.defaultValue 0
                        let offerSdp =
                            if contentLength > 0 && contentLength < 131072 then
                                let body = Array.zeroCreate contentLength
                                let alreadyHave = min trailingBody.Length contentLength
                                if alreadyHave > 0 then Buffer.BlockCopy(trailingBody, 0, body, 0, alreadyHave)
                                let mutable total = alreadyHave
                                while total < contentLength do
                                    let r = stream.Read(body, total, contentLength - total)
                                    if r <= 0 then total <- contentLength else total <- total + r
                                Encoding.UTF8.GetString(body)
                            else ""
                        match (if offerSdp.Length > 0 then onWhep offerSdp else None) with
                        | Some answer ->
                            let ansBytes = Encoding.UTF8.GetBytes(answer)
                            let header = sprintf "HTTP/1.1 201 Created\r\nContent-Type: application/sdp\r\nLocation: /whep\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: %d\r\nConnection: close\r\n\r\n" ansBytes.Length
                            let headerBytes = Encoding.UTF8.GetBytes(header)
                            (try stream.Write(headerBytes, 0, headerBytes.Length); stream.Write(ansBytes, 0, ansBytes.Length) with _ -> ())
                            tcp.Close()
                        | None ->
                            let response = "HTTP/1.1 500 Internal Server Error\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"
                            let responseBytes = Encoding.UTF8.GetBytes(response)
                            (try stream.Write(responseBytes, 0, responseBytes.Length) with _ -> ())
                            tcp.Close()

                elif requestLine.StartsWith("OPTIONS ") && requestPath = "/input" then
                    // CORS preflight
                    let response = "HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: POST\r\nAccess-Control-Allow-Headers: Content-Type\r\nAccess-Control-Max-Age: 86400\r\nConnection: close\r\n\r\n"
                    let responseBytes = Encoding.UTF8.GetBytes(response)
                    stream.Write(responseBytes, 0, responseBytes.Length)
                    tcp.Close()

                elif requestLine.StartsWith("GET ") && (requestPath = "/" || requestPath = "/index.html") then
                    let content = Encoding.UTF8.GetBytes(webContent)
                    let response = sprintf "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: %d\r\nConnection: close\r\n\r\n" content.Length
                    let responseBytes = Encoding.UTF8.GetBytes(response)
                    stream.Write(responseBytes, 0, responseBytes.Length)
                    stream.Write(content, 0, content.Length)
                    stream.Flush()
                    tcp.Close()

                else
                    let response = "HTTP/1.1 404 Not Found\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"
                    let responseBytes = Encoding.UTF8.GetBytes(response)
                    stream.Write(responseBytes, 0, responseBytes.Length)
                    tcp.Close()
        with ex ->
            printfn "[ws] Connection error: %s" ex.Message
            try tcp.Close() with _ -> ()

    and handleWsClient (client: WsClient) (preAuthed: bool) =
        // Pre-authed via X-Composit-Token header (proxy path) → skip the first-frame handshake.
        // Otherwise the first frame must authenticate: binary [0xFA, ...token]. Until then the
        // client is NOT in the broadcast list, so it receives no video and sends no input.
        let authed =
            if preAuthed then true
            else
                match WsFrame.readFrame client.Stream with
                | Some (WsFrame.OpBinary, payload) when payload.Length >= 1 && payload.[0] = 0xFAuy ->
                    tokenMatches (Encoding.UTF8.GetString(payload, 1, payload.Length - 1).Trim())
                | _ -> false
        if not authed then
            printfn "[ws] Client rejected from %A (bad/missing auth token)" client.Socket.Client.RemoteEndPoint
            try client.Socket.Close() with _ -> ()
        else
        clients.Add(client)
        requestKeyframe()
        cursorResendNeeded <- true  // re-send the current cursor to the new client
        printfn "[ws] Client authenticated + connected from %A" client.Socket.Client.RemoteEndPoint
        try
            while client.Writer.Active && running do
                match WsFrame.readFrame client.Stream with
                | Some (opcode, payload) ->
                    match opcode with
                    | WsFrame.OpBinary when payload.Length >= 1 ->
                        if payload.[0] = 0x06uy then
                            let now = Environment.TickCount64
                            if client.KeyframeRequestWindowStart = 0L || now - client.KeyframeRequestWindowStart > 3000L then
                                client.KeyframeRequestWindowStart <- now
                                client.KeyframeRequestCount <- 0
                            client.KeyframeRequestCount <- client.KeyframeRequestCount + 1
                            if client.KeyframeRequestCount >= 3 && not client.AllKeyframes then
                                client.AllKeyframes <- true
                                printfn "[ws] Compatibility all-keyframes=true (repeated keyframe requests)"
                            requestKeyframe()
                            printfn "[ws] Keyframe requested by client"
                        elif payload.[0] = 0x07uy && payload.Length >= 2 then
                            client.AllKeyframes <- payload.[1] <> 0uy
                            requestKeyframe()
                            printfn "[ws] Compatibility all-keyframes=%b" client.AllKeyframes
                        elif payload.[0] = 0x08uy && payload.Length >= 2 then
                            client.BitmapFallback <- payload.[1] <> 0uy
                            if not client.BitmapFallback then
                                client.Writer.ResetVideo()
                                requestKeyframe()
                            printfn "[ws] Bitmap fallback=%b" client.BitmapFallback
                        else
                            match parseInputMessage payload payload.Length with
                            | Some msg -> inputQueue.Enqueue(msg)
                            | None -> ()
                    | WsFrame.OpText ->
                        // WebRTC signaling: a JSON SDP offer in, JSON answer out.
                        // Marks the client WebRTC so SendFrame stops sending it H.264.
                        let text = Encoding.UTF8.GetString(payload)
                        match (onSignal text) with
                        | Some reply ->
                            client.WebRtc <- true
                            let bytes = Encoding.UTF8.GetBytes(reply)
                            let frame = WsFrame.buildFrame WsFrame.OpText bytes 0 bytes.Length
                            client.Writer.Enqueue(frame, false, false)
                        | None -> ()
                    | WsFrame.OpClose ->
                        client.Writer.Stop()
                    | WsFrame.OpPing ->
                        let pong = WsFrame.buildFrame WsFrame.OpPong payload 0 payload.Length
                        client.Writer.Enqueue(pong, false, false)
                    | _ -> ()
                | None ->
                    client.Writer.Stop()
        with _ ->
            client.Writer.Stop()

        printfn "[ws] Client disconnected"
        client.Writer.Stop()

    /// Accept loop
    let acceptLoop () =
        while running do
            try
                if listener.Pending() then
                    let tcp = listener.AcceptTcpClient()
                    connections.TryAdd(tcp, 0uy) |> ignore
                    ThreadPool.QueueUserWorkItem(fun _ ->
                        try
                            if running then handleConnection tcp
                            else tcp.Close()
                        finally
                            let mutable ignored = 0uy
                            connections.TryRemove(tcp, &ignored) |> ignore) |> ignore
                else
                    Thread.Sleep(10)
            with ex ->
                if running then
                    printfn "[ws] Accept error: %s" ex.Message

    /// Start the server
    member _.Start() =
        if running then ()
        else
            listener.Start()
            running <- true
            let thread = Thread(ThreadStart(acceptLoop))
            thread.IsBackground <- true
            thread.Start()
            acceptThread <- Some thread
            printfn "[ws] WebSocket server listening on port %d" port

    /// Send a video frame to all connected WebSocket clients.
    /// Wire the WebRTC signaling handler (offer text -> answer text option).
    member _.OnSignal with get () = onSignal and set v = onSignal <- v

    /// Wire the WHEP handler (raw SDP offer -> raw SDP answer option).
    member _.OnWhep with get () = onWhep and set v = onWhep <- v

    /// Any active (non-WebRTC) WS client currently connected — used to decide
    /// whether the encoder needs to run at all.
    member _.HasClients = clients |> Seq.exists (fun c -> c.Writer.Active && not c.WebRtc)

    /// Feed input bytes from a WebRTC DataChannel (same wire format as WS input
    /// frames) into the input queue.
    member _.InjectInput(payload: byte[]) =
        match parseInputMessage payload payload.Length with
        | Some msg -> inputQueue.Enqueue(msg)
        | None -> ()

    member _.SendFrame(nalData: byte[], isKeyframe: bool, timestampMs: uint32) =
        if not running || nalData.Length = 0 then ()
        else
            let msgLen = 6 + nalData.Length
            let msg = Array.zeroCreate msgLen
            msg.[0] <- 0x00uy
            msg.[1] <- if isKeyframe then 0uy else 1uy
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(2, 4), timestampMs)
            Buffer.BlockCopy(nalData, 0, msg, 6, nalData.Length)

            let frame = WsFrame.buildFrame WsFrame.OpBinary msg 0 msgLen

            for client in clients do
                if client.Writer.Active && not client.WebRtc && not client.BitmapFallback then
                    client.Writer.Enqueue(frame, true, isKeyframe)

    /// Send a raw RGBA framebuffer to clients that requested bitmap fallback.
    /// Wire format: [0x02, width:u16le, height:u16le, timestamp:u32le, rgba...].
    member _.SendBitmapFrame(framebuffer: byte[], width: int, height: int, timestampMs: uint32) =
        if not running || framebuffer.Length < width * height * 4 then ()
        else
            let outW = max 1 width
            let outH = max 1 height
            let headerLen = 9
            let msg = Array.zeroCreate<byte> (headerLen + outW * outH * 4)
            msg.[0] <- 0x02uy
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(1, 2), uint16 outW)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(3, 2), uint16 outH)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(5, 4), timestampMs)

            for y in 0 .. outH - 1 do
                let srcY = min (height - 1) (y * height / outH)
                for x in 0 .. outW - 1 do
                    let srcX = min (width - 1) (x * width / outW)
                    let srcOff = (srcY * width + srcX) * 4
                    let dstOff = headerLen + (y * outW + x) * 4
                    msg.[dstOff] <- framebuffer.[srcOff + 2]      // R from BGRA
                    msg.[dstOff + 1] <- framebuffer.[srcOff + 1]  // G
                    msg.[dstOff + 2] <- framebuffer.[srcOff]      // B
                    msg.[dstOff + 3] <- 255uy

            let frame = WsFrame.buildFrame WsFrame.OpBinary msg 0 msg.Length
            for client in clients do
                if client.Writer.Active && client.BitmapFallback then
                    client.Writer.Enqueue(frame, false, false)

    /// Send a cursor shape update to all connected WebSocket clients.
    /// Wire format: [0x01, shape] where shape is wp_cursor_shape enum value (0=hidden, 255=default)
    member _.SendCursorShape(shape: byte) =
        if not running then ()
        else
            let msg = [| 0x01uy; shape |]
            let frame = WsFrame.buildFrame WsFrame.OpBinary msg 0 msg.Length
            for client in clients do
                if client.Writer.Active then
                    client.Writer.Enqueue(frame, false, false)

    /// Send a custom cursor image (the app's cursor surface) to all clients.
    /// Wire format: [0x04, w:u16le, h:u16le, hotX:u16le, hotY:u16le, ...RGBA]. w=0 means none.
    member _.SendCursorImage(width: int, height: int, hotX: int, hotY: int, rgba: byte[]) =
        if not running then ()
        else
            let msg = Array.zeroCreate<byte> (9 + rgba.Length)
            msg.[0] <- 0x04uy
            BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(1, 2), uint16 width)
            BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(3, 2), uint16 height)
            BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(5, 2), uint16 hotX)
            BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(7, 2), uint16 hotY)
            if rgba.Length > 0 then Buffer.BlockCopy(rgba, 0, msg, 9, rgba.Length)
            let frame = WsFrame.buildFrame WsFrame.OpBinary msg 0 msg.Length
            for client in clients do
                if client.Writer.Active then
                    client.Writer.Enqueue(frame, false, false)

    /// True (once) after a client connects, so the compositor re-sends the current cursor.
    member _.ConsumeCursorResend() =
        if cursorResendNeeded then
            cursorResendNeeded <- false
            true
        else false

    /// Send a compositor pointer warp to web clients.
    /// Wire format: [0x03, x:u16le, y:u16le].
    member _.SendPointerWarp(x: int, y: int) =
        if not running then ()
        else
            let msg = Array.zeroCreate<byte> 5
            msg.[0] <- 0x03uy
            BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(1, 2), uint16 (max 0 x))
            BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(3, 2), uint16 (max 0 y))
            let frame = WsFrame.buildFrame WsFrame.OpBinary msg 0 msg.Length
            for client in clients do
                if client.Writer.Active then
                    client.Writer.Enqueue(frame, false, false)

    /// Send clipboard text to web clients (desktop→browser).
    /// Wire format: [0x09, len:u32le, utf8 text].
    member _.SendClipboard(text: string) =
        if not running then ()
        else
            let tb = System.Text.Encoding.UTF8.GetBytes text
            let msg = Array.zeroCreate<byte> (5 + tb.Length)
            msg.[0] <- 0x09uy
            BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(1, 4), uint32 tb.Length)
            if tb.Length > 0 then Buffer.BlockCopy(tb, 0, msg, 5, tb.Length)
            let frame = WsFrame.buildFrame WsFrame.OpBinary msg 0 msg.Length
            for client in clients do
                if client.Writer.Active then
                    client.Writer.Enqueue(frame, false, false)

    /// Poll for input messages from WebSocket clients
    member _.PollInput() : InputMessage list =
        let mutable messages = []
        let mutable msg = Unchecked.defaultof<InputMessage>
        while inputQueue.TryDequeue(&msg) do
            messages <- msg :: messages
        List.rev messages

    /// Number of active clients
    member _.ClientCount =
        let mutable count = 0
        for c in clients do
            if c.Writer.Active then count <- count + 1
        count

    /// Check and consume keyframe request (new client connected and needs a keyframe)
    member _.ConsumeKeyframeRequest() =
        Interlocked.Exchange(&keyframeNeeded, 0) <> 0

    /// Some browser decoders fail on delta frames. This exposes a compatibility mode
    /// requested by those clients so the compositor can force IDR frames until they leave.
    member _.NeedsAllKeyframes =
        let mutable needed = false
        for c in clients do
            if c.Writer.Active && c.AllKeyframes then needed <- true
        needed

    member _.NeedsBitmapFallback =
        let mutable needed = false
        for c in clients do
            if c.Writer.Active && c.BitmapFallback then needed <- true
        needed

    interface IDisposable with
        member _.Dispose() =
            running <- false
            try listener.Stop() with _ -> ()
            for c in clients do
                c.Writer.Stop()
            for connection in connections.Keys do
                ThreadPool.QueueUserWorkItem(fun _ -> try connection.Close() with _ -> ()) |> ignore
            // The accept loop is background work; shutdown must not wait for it.
            printfn "[ws] Server stopped"
