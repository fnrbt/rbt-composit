/// Wayland display server (mirrors wl_display server-side)
/// Handles client connections, protocol dispatch, globals
module Composit.Display

open System
open System.IO
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open Composit.WlCore
open Composit.EventLoop

#nowarn "9"

/// Unix socket interop
module private Unix =
    [<Literal>]
    let AF_UNIX = 1
    [<Literal>]
    let SOCK_STREAM = 1
    [<Literal>]
    let SOCK_CLOEXEC = 0x80000

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type SockaddrUn =
        val mutable SunFamily: uint16
        [<MarshalAs(UnmanagedType.ByValTStr, SizeConst = 108)>]
        val mutable SunPath: string

    [<DllImport("libc", SetLastError = true)>]
    extern int socket(int domain, int ``type``, int protocol)

    [<DllImport("libc", SetLastError = true)>]
    extern int bind(int sockfd, SockaddrUn& addr, int addrlen)

    [<DllImport("libc", SetLastError = true)>]
    extern int listen(int sockfd, int backlog)

    [<DllImport("libc", SetLastError = true)>]
    extern int accept4(int sockfd, nativeint addr, nativeint addrlen, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int close(int fd)

    [<DllImport("libc", SetLastError = true)>]
    extern int unlink(string pathname)

    [<DllImport("libc", SetLastError = true, EntryPoint = "read")>]
    extern int64 read(int fd, byte[] buf, unativeint count)

    [<DllImport("libc", SetLastError = true, EntryPoint = "write")>]
    extern int64 write(int fd, byte[] buf, unativeint count)

/// Wayland message header (8 bytes)
[<Struct; StructLayout(LayoutKind.Sequential)>]
type WlMessageHeader = {
    ObjectId: uint32
    SizeAndOpcode: uint32  // size (upper 16) | opcode (lower 16)
}

module WlMessageHeader =
    let getSize (h: WlMessageHeader) = int (h.SizeAndOpcode >>> 16)
    let getOpcode (h: WlMessageHeader) = int (h.SizeAndOpcode &&& 0xFFFFu)
    let create objectId opcode size =
        { ObjectId = objectId; SizeAndOpcode = (uint32 size <<< 16) ||| uint32 opcode }

/// Connected client
type WlClient = {
    Id: int
    Fd: int
    mutable ObjectIdCounter: uint32
    Objects: System.Collections.Generic.Dictionary<uint32, obj>
}

module WlClient =
    let create id fd = {
        Id = id
        Fd = fd
        ObjectIdCounter = 1u
        Objects = System.Collections.Generic.Dictionary<uint32, obj>()
    }

    let nextObjectId (client: WlClient) =
        let id = client.ObjectIdCounter
        client.ObjectIdCounter <- client.ObjectIdCounter + 1u
        id

/// Global registry entry
type WlGlobal = {
    Name: uint32
    Interface: string
    Version: uint32
    BindCallback: WlClient -> uint32 -> unit
}

/// Wayland display server
type WlDisplay(loop: IoUringEventLoop) =
    let mutable socketFd = -1
    let mutable socketPath = ""
    let mutable running = false
    let mutable nextClientId = 1
    let mutable nextGlobalName = 1u

    let clients = System.Collections.Generic.Dictionary<int, WlClient>()
    let globals = System.Collections.Generic.Dictionary<uint32, WlGlobal>()
    let mutable clientConnectedHandler: (int -> unit) option = None

    let destroySignal = WlSignal<unit>()

    /// Create the listening socket
    member private _.CreateSocket(name: string) =
        let runtimeDir =
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
            |> Option.ofObj
            |> Option.defaultValue "/tmp"

        socketPath <- Path.Combine(runtimeDir, name)

        // Remove existing socket
        Unix.unlink(socketPath) |> ignore

        // Create socket
        socketFd <- Unix.socket(Unix.AF_UNIX, Unix.SOCK_STREAM ||| Unix.SOCK_CLOEXEC, 0)
        if socketFd < 0 then
            failwith "Failed to create socket"

        // Bind
        let mutable addr = Unix.SockaddrUn()
        addr.SunFamily <- uint16 Unix.AF_UNIX
        addr.SunPath <- socketPath

        let ret = Unix.bind(socketFd, &addr, 110)  // sizeof(sockaddr_un)
        if ret < 0 then
            Unix.close(socketFd) |> ignore
            failwithf "Failed to bind socket to %s" socketPath

        // Listen
        let ret = Unix.listen(socketFd, 128)
        if ret < 0 then
            Unix.close(socketFd) |> ignore
            failwithf "Failed to listen on socket"

        socketPath

    /// Accept new client connection
    member private this.AcceptClient() =
        let clientFd = Unix.accept4(socketFd, 0n, 0n, Unix.SOCK_CLOEXEC)
        if clientFd >= 0 then
            printfn "[display] Client connected: fd=%d" clientFd

            // Notify handler - let external code handle the client
            match clientConnectedHandler with
            | Some handler -> handler clientFd
            | None ->
                // No handler - close the connection
                Unix.close(clientFd) |> ignore

    /// Handle data from client
    member private this.HandleClientData(fd: int, flags: PollFlags) =
        match clients.TryGetValue(fd) with
        | true, client ->
            if flags.HasFlag(PollFlags.Hup) || flags.HasFlag(PollFlags.Err) then
                this.DisconnectClient(client)
            else if flags.HasFlag(PollFlags.In) then
                // Read message header
                let headerBuf = Array.zeroCreate<byte> 8
                let n = Unix.read(fd, headerBuf, 8un)
                if n <= 0L then
                    this.DisconnectClient(client)
                else
                    let objectId = BitConverter.ToUInt32(headerBuf, 0)
                    let sizeAndOpcode = BitConverter.ToUInt32(headerBuf, 4)
                    let size = int (sizeAndOpcode >>> 16)
                    let opcode = int (sizeAndOpcode &&& 0xFFFFu)

                    // Read remaining payload
                    if size > 8 then
                        let payload = Array.zeroCreate<byte> (size - 8)
                        Unix.read(fd, payload, unativeint (size - 8)) |> ignore
                        this.HandleMessage(client, objectId, opcode, payload)
                    else
                        this.HandleMessage(client, objectId, opcode, [||])
        | _ -> ()

    /// Disconnect client
    member private _.DisconnectClient(client: WlClient) =
        printfn "[display] Client %d disconnected" client.Id
        clients.Remove(client.Fd) |> ignore
        Unix.close(client.Fd) |> ignore

    /// Handle incoming message
    member private this.HandleMessage(client: WlClient, objectId: uint32, opcode: int, payload: byte[]) =
        // Object 1 is always wl_display
        if objectId = 1u then
            match opcode with
            | 0 -> // sync
                let callbackId = BitConverter.ToUInt32(payload, 0)
                this.SendCallback(client, callbackId)
            | 1 -> // get_registry
                let registryId = BitConverter.ToUInt32(payload, 0)
                client.Objects.[registryId] <- "wl_registry"
                this.SendRegistryGlobals(client)
            | _ ->
                printfn "[display] Unknown wl_display opcode: %d" opcode
        else
            // Handle other objects
            printfn "[display] Message for object %d opcode %d" objectId opcode

    /// Send sync callback done
    member private _.SendCallback(client: WlClient, callbackId: uint32) =
        // wl_callback.done event (opcode 0)
        let msg = Array.zeroCreate<byte> 12
        BitConverter.GetBytes(callbackId).CopyTo(msg, 0)
        BitConverter.GetBytes(((12u <<< 16) ||| 0u)).CopyTo(msg, 4)  // size=12, opcode=0
        BitConverter.GetBytes(0u).CopyTo(msg, 8)  // serial
        Unix.write(client.Fd, msg, 12un) |> ignore

    /// Send registry global events
    member private _.SendRegistryGlobals(client: WlClient) =
        for kvp in globals do
            let g = kvp.Value
            let interfaceBytes = Encoding.UTF8.GetBytes(g.Interface + "\x00")
            let paddedLen = (interfaceBytes.Length + 3) &&& ~~~3  // 4-byte align

            // wl_registry.global event (opcode 0)
            // header (8) + name (4) + string_len (4) + string + version (4)
            let msgSize = 8 + 4 + 4 + paddedLen + 4
            let msg = Array.zeroCreate<byte> msgSize

            // Find registry object id (assume 2 for now)
            BitConverter.GetBytes(2u).CopyTo(msg, 0)
            BitConverter.GetBytes(((uint32 msgSize <<< 16) ||| 0u)).CopyTo(msg, 4)
            BitConverter.GetBytes(g.Name).CopyTo(msg, 8)
            BitConverter.GetBytes(uint32 interfaceBytes.Length).CopyTo(msg, 12)
            Array.Copy(interfaceBytes, 0, msg, 16, interfaceBytes.Length)
            BitConverter.GetBytes(g.Version).CopyTo(msg, 16 + paddedLen)

            Unix.write(client.Fd, msg, unativeint msgSize) |> ignore

    /// Add a global
    member _.AddGlobal(iface: string, version: uint32, bind: WlClient -> uint32 -> unit) =
        let name = nextGlobalName
        nextGlobalName <- nextGlobalName + 1u
        globals.[name] <- {
            Name = name
            Interface = iface
            Version = version
            BindCallback = bind
        }
        name

    /// Create display with auto-generated socket name
    member this.AddSocketAuto() =
        let mutable i = 0
        let mutable path = ""
        while path = "" && i < 32 do
            let name = sprintf "wayland-%d" i
            try
                path <- this.CreateSocket(name)
            with _ ->
                i <- i + 1
        if path = "" then
            failwith "Could not create socket"
        path

    /// Get socket name
    member _.SocketName =
        if socketPath <> "" then
            Path.GetFileName(socketPath)
        else
            ""

    /// Get event loop
    member _.EventLoop = loop

    /// Start accepting connections (non-blocking - adds to event loop)
    member this.Start() =
        // Add socket to event loop for accepting connections
        loop.AddFd(socketFd, PollFlags.In, fun _ ->
            this.AcceptClient()
        ) |> ignore
        running <- true

    /// Run the display (blocking)
    member this.Run() =
        this.Start()
        printfn "[display] Running on %s" (this.SocketName)
        loop.Run()

    /// Terminate
    member _.Terminate() =
        running <- false
        loop.Terminate()

    /// Destroy signal
    member _.DestroySignal = destroySignal

    /// Add a handler for new client connections
    member _.AddClientConnectedHandler(handler: int -> unit) =
        clientConnectedHandler <- Some handler

    /// Flush pending data to all clients (no-op for now, data is sent immediately)
    member _.FlushClients() =
        () // Messages are sent immediately in current implementation

    /// Cleanup
    member _.Destroy() =
        destroySignal.Emit(())
        if socketFd >= 0 then
            Unix.close(socketFd) |> ignore
            socketFd <- -1
        if socketPath <> "" then
            Unix.unlink(socketPath) |> ignore
            socketPath <- ""
        for kvp in clients do
            Unix.close(kvp.Value.Fd) |> ignore
        clients.Clear()

    interface IDisposable with
        member this.Dispose() = this.Destroy()
