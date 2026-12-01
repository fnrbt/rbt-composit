module internal Composit.WaylandTransport

open System
open System.Buffers.Binary
open System.Runtime.InteropServices
open FSharp.NativeInterop
open Composit.Compositor

#nowarn "9"

module private Native =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Iovec =
        val mutable Base: nativeint
        val mutable Length: unativeint

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Msghdr =
        val mutable Name: nativeint
        val mutable NameLength: uint32
        val mutable Iov: nativeint
        val mutable IovLength: unativeint
        val mutable Control: nativeint
        val mutable ControlLength: unativeint
        val mutable Flags: int

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint recvmsg(int fd, Msghdr& msg, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint sendmsg(int fd, Msghdr& msg, int flags)

    [<DllImport("libc")>]
    extern int shutdown(int fd, int how)

    [<DllImport("libc")>]
    extern int close(int fd)

    let MSG_DONTWAIT = 0x40
    let MSG_NOSIGNAL = 0x4000
    let MSG_CMSG_CLOEXEC = 0x40000000
    let MSG_CTRUNC = 0x8
    let SOL_SOCKET = 1
    let SCM_RIGHTS = 1
    let EINTR = 4
    let EAGAIN = 11

let private maxRequestSize = 65532 // Largest aligned size in a Wayland header's 16-bit field.
let private maxRightsPerMessage = 253 // Linux SCM_MAX_FD.
let private maxPendingFds = 256
let private maxPendingWriteBytes = 4 * 1024 * 1024
let private cmsgHeaderSize = sizeof<unativeint> + 2 * sizeof<int>
let private cmsgAlign size = (size + sizeof<unativeint> - 1) &&& ~~~(sizeof<unativeint> - 1)

type private ReadStatus =
    | Data
    | WouldBlock
    | Eof
    | ReadFailed

/// Append stream bytes and any attached descriptors. Would-block is not EOF.
let private readClientMessage (client: Client) =
    let start = client.ReceiveCount
    if start = client.ReceiveBuffer.Length then
        let bigger = Array.zeroCreate<byte> (min maxRequestSize (start * 2))
        Buffer.BlockCopy(client.ReceiveBuffer, 0, bigger, 0, start)
        client.ReceiveBuffer <- bigger

    let buf = client.ReceiveBuffer
    let controlSize = cmsgAlign (cmsgHeaderSize + maxRightsPerMessage * sizeof<int>)
    let control = NativePtr.stackalloc<byte> controlSize
    use bufPin = fixed buf
    let mutable iov = Native.Iovec()
    iov.Base <- NativePtr.toNativeInt (NativePtr.add bufPin start)
    iov.Length <- unativeint (buf.Length - start)
    use iovPin = fixed &iov

    let mutable msg = Native.Msghdr()
    msg.Iov <- NativePtr.toNativeInt iovPin
    msg.IovLength <- 1un
    msg.Control <- NativePtr.toNativeInt control
    msg.ControlLength <- unativeint controlSize
    let recvFlags = Native.MSG_DONTWAIT ||| Native.MSG_CMSG_CLOEXEC
    let mutable n = Native.recvmsg(client.Fd, &msg, recvFlags)
    while n < 0n && Marshal.GetLastPInvokeError() = Native.EINTR do
        n <- Native.recvmsg(client.Fd, &msg, recvFlags)

    if n < 0n then
        if Marshal.GetLastPInvokeError() = Native.EAGAIN then WouldBlock else ReadFailed
    elif n = 0n then Eof
    else
        client.ReceiveCount <- start + int n
        let controlLen = int msg.ControlLength
        let mutable offset = 0
        let mutable valid = true
        while valid && offset + cmsgHeaderSize <= controlLen do
            let header = msg.Control + nativeint offset
            let len = int (NativePtr.read (NativePtr.ofNativeInt<unativeint> header))
            if len < cmsgHeaderSize || len > controlLen - offset then
                valid <- false
            else
                let level = NativePtr.read (NativePtr.ofNativeInt<int> (header + nativeint sizeof<unativeint>))
                let kind = NativePtr.read (NativePtr.ofNativeInt<int> (header + nativeint (sizeof<unativeint> + sizeof<int>)))
                if level = Native.SOL_SOCKET && kind = Native.SCM_RIGHTS then
                    // The kernel may install some fds even when MSG_CTRUNC is set.
                    let data = NativePtr.ofNativeInt<int> (header + nativeint cmsgHeaderSize)
                    for i = 0 to (len - cmsgHeaderSize) / sizeof<int> - 1 do
                        client.ReceivedFds.Enqueue(NativePtr.get data i)
                offset <- offset + cmsgAlign len

        if valid && (msg.Flags &&& Native.MSG_CTRUNC = 0) then Data else ReadFailed

/// Bytes written; 0 for would-block, -1 for a dead connection.
let private sendToClient fd (bytes: byte[]) offset count (fds: int[]) =
    use pin = fixed bytes
    let mutable iov = Native.Iovec()
    iov.Base <- NativePtr.toNativeInt (NativePtr.add pin offset)
    iov.Length <- unativeint count
    use iovPin = fixed &iov
    let mutable msg = Native.Msghdr()
    msg.Iov <- NativePtr.toNativeInt iovPin
    msg.IovLength <- 1un

    if fds.Length <> 0 then
        let len = cmsgHeaderSize + fds.Length * sizeof<int>
        let space = cmsgAlign len
        let control = NativePtr.stackalloc<byte> space |> NativePtr.toNativeInt
        NativePtr.write (NativePtr.ofNativeInt<unativeint> control) (unativeint len)
        let fields = NativePtr.ofNativeInt<int> (control + nativeint sizeof<unativeint>)
        NativePtr.set fields 0 Native.SOL_SOCKET
        NativePtr.set fields 1 Native.SCM_RIGHTS
        for i = 0 to fds.Length - 1 do
            NativePtr.set fields (i + 2) fds.[i]
        msg.Control <- control
        msg.ControlLength <- unativeint space

    let sendFlags = Native.MSG_DONTWAIT ||| Native.MSG_NOSIGNAL
    let mutable n = Native.sendmsg(fd, &msg, sendFlags)
    while n < 0n && Marshal.GetLastPInvokeError() = Native.EINTR do
        n <- Native.sendmsg(fd, &msg, sendFlags)
    if n > 0n then int n
    elif n < 0n && Marshal.GetLastPInvokeError() = Native.EAGAIN then 0
    else -1

let stop (client: Client) =
    if not client.TransportFailed then
        client.TransportFailed <- true
        // Wake any pending io_uring polls, even after their managed source is removed.
        Native.shutdown(client.Fd, 2 (* SHUT_RDWR *)) |> ignore

let private closeQueuedFds (queue: System.Collections.Generic.Queue<int>) =
    while queue.Count > 0 do Native.close(queue.Dequeue()) |> ignore

let private closeWriteFds (fds: int[]) =
    for fd in fds do Native.close(fd) |> ignore

let release (client: Client) =
    closeQueuedFds client.ReceivedFds
    closeQueuedFds client.FdsToSend
    while client.PendingWrites.Count <> 0 do
        closeWriteFds (client.PendingWrites.Dequeue().Fds)

/// Advance the ordered write queue on POLLOUT. A successful short write has
/// already transferred its SCM_RIGHTS; do not attach them to the remaining bytes.
let drainWrites (client: Client) =
    let mutable writable = true
    while writable && not client.TransportFailed && client.PendingWrites.Count <> 0 do
        let first = client.PendingWrites.Peek()
        let n = sendToClient client.Fd first.Bytes first.Offset (first.Bytes.Length - first.Offset) first.Fds
        if n < 0 then
            stop client
        elif n = 0 then
            writable <- false
        else
            if first.Fds.Length <> 0 then
                closeWriteFds first.Fds
                client.PendingWriteFds <- client.PendingWriteFds - first.Fds.Length
                first.Fds <- Array.empty
            first.Offset <- first.Offset + n
            client.PendingWriteBytes <- client.PendingWriteBytes - n
            if first.Offset = first.Bytes.Length then
                client.PendingWrites.Dequeue() |> ignore
    if client.WriteClosing && client.PendingWrites.Count = 0 then stop client

/// Move staged events (including cross-client FD events) into the socket stream.
/// Copy only the unsent bytes so encoders can immediately reuse SendBuffer.
let flushClient (client: Client) =
    if client.TransportFailed || client.WriteClosing then
        client.SendOffset <- 0
        closeQueuedFds client.FdsToSend
    else
        let count = client.SendOffset
        if count > 0 then
            let fdCount = client.FdsToSend.Count
            if fdCount > maxRightsPerMessage || fdCount > maxPendingFds - client.PendingWriteFds then
                stop client
            else
                let fds = if fdCount = 0 then Array.empty else client.FdsToSend.ToArray()
                client.FdsToSend.Clear()
                let n =
                    if client.PendingWrites.Count = 0 then sendToClient client.Fd client.SendBuffer 0 count fds
                    else 0
                if n > 0 then closeWriteFds fds
                let unsentFds = if n > 0 then Array.empty else fds
                if n < 0 || count - n > maxPendingWriteBytes - client.PendingWriteBytes then
                    closeWriteFds unsentFds
                    stop client
                elif n < count then
                    client.PendingWrites.Enqueue {
                        Bytes = client.SendBuffer.AsSpan(n, count - n).ToArray()
                        Offset = 0
                        Fds = unsentFds
                    }
                    client.PendingWriteBytes <- client.PendingWriteBytes + count - n
                    client.PendingWriteFds <- client.PendingWriteFds + unsentFds.Length
                    match client.WritableSource, client.RegisterWritable with
                    | None, Some register -> client.WritableSource <- Some (register ())
                    | _ -> ()
            // Generated encoders leave alignment padding untouched. Start the
            // next batch with clean staging bytes, after any short-write copy.
            client.SendBuffer.AsSpan(0, count).Clear()
            client.SendOffset <- 0

        if client.CloseAfterFlush then
            client.WriteClosing <- true
            if client.PendingWrites.Count = 0 then stop client

/// Dispatch complete requests, retaining a partial header or body for the next read.
let processClientData (state: CompositorState) (client: Client) =
    match readClientMessage client with
    | WouldBlock -> true
    | ReadFailed -> false
    | Eof ->
        // A peer may finish writing before it has read the last responses.
        if client.ReceiveCount <> 0 || client.ReceivedFds.Count <> 0 then false
        else
            client.CloseAfterFlush <- true
            flushClient client
            not client.TransportFailed
    | Data ->
        let buf = client.ReceiveBuffer
        let len = client.ReceiveCount
        let mutable off = 0
        let mutable complete = true
        let mutable valid = true
        // Some legacy handlers start at offset zero. Never discard pre-existing events.
        if len >= 8 then
            for target in state.Clients do
                if target.SendOffset <> 0 then flushClient target

        while complete && valid && not (client.TransportFailed || client.CloseAfterFlush) && len - off >= 8 do
            let objectId = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off, 4))
            let sizeOp = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 4, 4))
            let size = int (sizeOp >>> 16)
            if size < 8 || size % 4 <> 0 then
                valid <- false
            elif size > len - off then
                complete <- false
            else
                let opcode = uint16 (sizeOp &&& 0xffffu)
                // Decoders use the byte array's end as the payload limit.
                let payload = buf.AsSpan(off + 8, size - 8).ToArray()
                valid <-
                    try
                        dispatchMessage client state objectId opcode payload 0 None
                        true
                    with
                    | :? ArgumentOutOfRangeException
                    | :? IndexOutOfRangeException -> false
                off <- off + size

                // Clipboard/DnD and IME can stage bytes and fds on other clients.
                for target in state.Clients do
                    if target.SendOffset <> 0 || target.CloseAfterFlush then flushClient target

        if valid && client.ReceivedFds.Count <= maxPendingFds && not client.TransportFailed then
            let remaining = len - off
            if off > 0 && remaining > 0 then Buffer.BlockCopy(buf, off, buf, 0, remaining)
            client.ReceiveCount <- remaining
            true
        else false
