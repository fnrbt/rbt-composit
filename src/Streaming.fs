/// UDP streaming server for remote desktop: NAL packetization, input handling, bandwidth adaptation
module Composit.Streaming

open System
open System.Net
open System.Net.Sockets
open System.Buffers.Binary

// ============================================================================
// Wire Protocol Types
// ============================================================================

/// Input messages from remote clients
type InputMessage =
    | MouseMove of x: int * y: int
    | MouseButton of button: int * pressed: bool
    | KeyDown of scancode: uint32
    | KeyUp of scancode: uint32
    | Scroll of dx: int * dy: int
    | SetClipboard of text: string
    | SetResolution of width: int * height: int
    | FileBegin of id: uint32 * name: string * size: int
    | FileChunk of id: uint32 * data: byte[]
    | FileEnd of id: uint32

/// Receiver report from client (bandwidth feedback)
type ReceiverReport = {
    HighestSeq: uint32
    LossCount: uint32
    JitterUs: uint32
    RttEchoMs: uint32
}

// ============================================================================
// Wire Protocol Constants
// ============================================================================

/// Video packet header size (16 bytes)
[<Literal>]
let VideoHeaderSize = 16

/// Maximum payload per UDP packet (MTU-safe)
[<Literal>]
let MaxPayloadSize = 1200

/// Input message type codes
module InputType =
    [<Literal>]
    let MouseMove = 1uy
    [<Literal>]
    let MouseButton = 2uy
    [<Literal>]
    let KeyDown = 3uy
    [<Literal>]
    let KeyUp = 4uy
    [<Literal>]
    let Scroll = 5uy
    [<Literal>]
    let SetClipboard = 9uy
    [<Literal>]
    let SetResolution = 10uy
    [<Literal>]
    let FileBegin = 11uy
    [<Literal>]
    let FileChunk = 12uy
    [<Literal>]
    let FileEnd = 13uy
    [<Literal>]
    let ReceiverReport = 0xFFuy

// ============================================================================
// Packet Building
// ============================================================================

/// Build a video packet header into a buffer
let writeVideoHeader (buf: byte[]) (offset: int) (seqNum: uint32) (timestampMs: uint32)
                     (fragIdx: uint16) (fragCount: uint16) (frameType: byte) (flags: byte) (payloadLen: uint16) =
    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), seqNum)
    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset + 4, 4), timestampMs)
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset + 8, 2), fragIdx)
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset + 10, 2), fragCount)
    buf.[offset + 12] <- frameType
    buf.[offset + 13] <- flags
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset + 14, 2), payloadLen)

// ============================================================================
// Input Message Parsing
// ============================================================================

/// Parse an input message from raw bytes
let parseInputMessage (data: byte[]) (len: int) : InputMessage option =
    if len < 1 then None
    else
        match data.[0] with
        | InputType.MouseMove when len >= 5 ->
            let x = int (BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(1, 2)))
            let y = int (BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(3, 2)))
            Some (MouseMove(x, y))
        | InputType.MouseButton when len >= 3 ->
            let button = int data.[1]
            let pressed = data.[2] <> 0uy
            Some (MouseButton(button, pressed))
        | InputType.KeyDown when len >= 5 ->
            let scancode = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4))
            Some (KeyDown scancode)
        | InputType.KeyUp when len >= 5 ->
            let scancode = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4))
            Some (KeyUp scancode)
        | InputType.Scroll when len >= 5 ->
            let dx = int (BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(1, 2)))
            let dy = int (BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(3, 2)))
            Some (Scroll(dx, dy))
        | InputType.SetClipboard when len >= 5 ->
            // [0x09, len:u32le, utf8 text]
            let tlen = int (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4)))
            if tlen >= 0 && len >= 5 + tlen then
                Some (SetClipboard(System.Text.Encoding.UTF8.GetString(data, 5, tlen)))
            else None
        | InputType.SetResolution when len >= 5 ->
            // [0x0A, w:u16le, h:u16le]
            let w = int (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1, 2)))
            let h = int (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(3, 2)))
            Some (SetResolution(w, h))
        | InputType.FileBegin when len >= 11 ->
            // [0x0B, id:u32le, nameLen:u16le, name(utf8), size:u32le]
            let id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4))
            let nameLen = int (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(5, 2)))
            if len >= 11 + nameLen then
                let name = System.Text.Encoding.UTF8.GetString(data, 7, nameLen)
                let size = int (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(7 + nameLen, 4)))
                Some (FileBegin(id, name, size))
            else None
        | InputType.FileChunk when len >= 5 ->
            // [0x0C, id:u32le, bytes…]
            let id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4))
            Some (FileChunk(id, data.[5 .. len - 1]))
        | InputType.FileEnd when len >= 5 ->
            Some (FileEnd(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4))))
        | _ -> None

/// Parse a receiver report from raw bytes
let parseReceiverReport (data: byte[]) (len: int) : ReceiverReport option =
    if len >= 17 && data.[0] = InputType.ReceiverReport then
        Some {
            HighestSeq = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4))
            LossCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(5, 4))
            JitterUs = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(9, 4))
            RttEchoMs = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(13, 4))
        }
    else None

// ============================================================================
// Client Tracking
// ============================================================================

type StreamClient = {
    EndPoint: IPEndPoint
    mutable LastSeen: int64
    mutable LastReport: ReceiverReport option
    mutable TotalLossAtLastCheck: uint32
}

// ============================================================================
// Bandwidth Adaptation
// ============================================================================

type BandwidthController() =
    let mutable lastLossCount = 0u
    let mutable lastCheckTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
    let mutable currentBitrate = 5_000_000L // 5 Mbps default

    /// Minimum bitrate (500 kbps)
    static let minBitrate = 500_000L
    /// Maximum bitrate (50 Mbps)
    static let maxBitrate = 50_000_000L

    member _.CurrentBitrate = currentBitrate

    /// Process a receiver report and adjust bitrate.
    /// Returns the new target bitrate and whether a keyframe should be requested.
    member _.ProcessReport(report: ReceiverReport, encoder: Composit.Encoder.VideoEncoder) =
        let now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        let elapsed = now - lastCheckTime
        if elapsed < 500L then () // Don't adjust more than every 500ms
        else
            lastCheckTime <- now
            let lossInInterval = report.LossCount - lastLossCount
            lastLossCount <- report.LossCount

            // Estimate loss rate over interval
            // If we sent ~60 packets/sec * (elapsed/1000) frames
            let estimatedPackets = max 1u (uint32 (60.0 * float elapsed / 1000.0))
            let lossRate = float lossInInterval / float estimatedPackets

            if lossRate > 0.02 then
                // >2% loss: decrease bitrate by 20%
                currentBitrate <- max minBitrate (int64 (float currentBitrate * 0.8))
                encoder.SetBitrate(currentBitrate)
                // Request keyframe on significant loss
                if lossRate > 0.05 then
                    encoder.RequestKeyframe()
            elif lossRate < 0.005 then
                // <0.5% loss: increase bitrate by 5%
                currentBitrate <- min maxBitrate (int64 (float currentBitrate * 1.05))
                encoder.SetBitrate(currentBitrate)

// ============================================================================
// Streaming Server
// ============================================================================

type StreamingServer(port: int) =
    let socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
    let clients = System.Collections.Concurrent.ConcurrentDictionary<string, StreamClient>()
    let inputQueue = System.Collections.Concurrent.ConcurrentQueue<InputMessage>()
    let reportQueue = System.Collections.Concurrent.ConcurrentQueue<ReceiverReport>()
    let mutable seqNum = 0u
    let mutable disposed = false
    let recvBuf = Array.zeroCreate<byte> 2048
    let sendBuf = Array.zeroCreate<byte> (VideoHeaderSize + MaxPayloadSize)
    let bandwidth = BandwidthController()

    /// Start listening on the UDP port
    member _.Start() =
        socket.Bind(IPEndPoint(IPAddress.Any, port))
        socket.Blocking <- false
        printfn "[streaming] UDP server listening on port %d" port

    /// Fragment and send a NAL unit to all connected clients
    member _.SendFrame(nalData: byte[], isKeyframe: bool, timestampMs: uint32) =
        if disposed || nalData.Length = 0 then ()
        else
            let fragCount = (nalData.Length + MaxPayloadSize - 1) / MaxPayloadSize
            let frameType = if isKeyframe then 0uy else 1uy

            for i in 0..fragCount-1 do
                let offset = i * MaxPayloadSize
                let payloadLen = min MaxPayloadSize (nalData.Length - offset)

                writeVideoHeader sendBuf 0 seqNum timestampMs
                    (uint16 i) (uint16 fragCount) frameType 0uy (uint16 payloadLen)
                Buffer.BlockCopy(nalData, offset, sendBuf, VideoHeaderSize, payloadLen)

                let totalLen = VideoHeaderSize + payloadLen

                // Send to all clients
                for kvp in clients do
                    try
                        socket.SendTo(sendBuf, 0, totalLen, SocketFlags.None, kvp.Value.EndPoint) |> ignore
                    with
                    | :? SocketException -> () // Client may have disconnected

                seqNum <- seqNum + 1u

    /// Poll for incoming messages (non-blocking). Returns accumulated input messages.
    member _.PollInput() : InputMessage list =
        // Read all available datagrams
        let mutable remoteEp = IPEndPoint(IPAddress.Any, 0) :> EndPoint
        let mutable keepReading = true
        while keepReading do
            try
                let len = socket.ReceiveFrom(recvBuf, 0, recvBuf.Length, SocketFlags.None, &remoteEp)
                if len > 0 then
                    let ep = remoteEp :?> IPEndPoint
                    let key = ep.ToString()
                    let now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

                    // Register or update client
                    clients.AddOrUpdate(key,
                        (fun _ -> { EndPoint = ep; LastSeen = now; LastReport = None; TotalLossAtLastCheck = 0u }),
                        (fun _ c -> c.LastSeen <- now; c)) |> ignore

                    // Parse message
                    if len >= 1 && recvBuf.[0] = InputType.ReceiverReport then
                        match parseReceiverReport recvBuf len with
                        | Some report -> reportQueue.Enqueue(report)
                        | None -> ()
                    else
                        match parseInputMessage recvBuf len with
                        | Some msg -> inputQueue.Enqueue(msg)
                        | None -> ()
            with
            | :? SocketException as ex when ex.SocketErrorCode = SocketError.WouldBlock ->
                keepReading <- false
            | :? SocketException ->
                keepReading <- false

        // Drain input queue
        let mutable messages = []
        let mutable msg = Unchecked.defaultof<InputMessage>
        while inputQueue.TryDequeue(&msg) do
            messages <- msg :: messages
        List.rev messages

    /// Process receiver reports and adjust encoder bitrate
    member _.ProcessReports(encoder: Composit.Encoder.VideoEncoder) =
        let mutable report = Unchecked.defaultof<ReceiverReport>
        while reportQueue.TryDequeue(&report) do
            bandwidth.ProcessReport(report, encoder)

    /// Remove stale clients (not seen in >5 seconds)
    member _.PruneClients() =
        let now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        for kvp in clients do
            if now - kvp.Value.LastSeen > 5000L then
                clients.TryRemove(kvp.Key) |> ignore

    /// Number of connected clients
    member _.ClientCount = clients.Count

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                try socket.Close() with _ -> ()
                printfn "[streaming] Server stopped"
