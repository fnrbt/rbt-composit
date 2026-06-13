/// File-drop relay. The browser sends dropped files over the transport; this
/// accumulates each and, on completion, forwards `(name, bytes)` over a unix
/// socket to a connected agent (which writes it to disk wherever the apps live).
/// The compositor never touches a filesystem — it stays decoupled from the
/// deployment (bare host / container / sandbox), like the SpawnClient seam.
///
/// Agent framing per file: [nameLen:u16le, name(utf8), dataLen:u32le, data].
module Composit.FileDrop

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Threading

#nowarn "9"

module private Native =
    let [<Literal>] AF_UNIX = 1
    let [<Literal>] SOCK_STREAM = 1
    let [<Literal>] SOCK_CLOEXEC = 0x80000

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
    [<DllImport("libc", SetLastError = true, EntryPoint = "write")>]
    extern int64 write(int fd, byte[] buf, unativeint count)

let private agents = List<int>()
let private gate = obj ()
type private Pending = { Name: string; Buf: List<byte> }
let private pending = Dictionary<uint32, Pending>()

let mutable SocketPath = ""

let private sanitize (name: string) =
    let n = try IO.Path.GetFileName name with _ -> name
    if String.IsNullOrWhiteSpace n then "dropped-file" else n

let private writeAll (fd: int) (data: byte[]) : bool =
    let mutable off = 0
    let mutable ok = true
    while ok && off < data.Length do
        let chunk = if off = 0 then data else data.[off..]
        let n = int (Native.write(fd, chunk, unativeint (data.Length - off)))
        if n <= 0 then ok <- false else off <- off + n
    ok

let private frame (name: string) (data: byte[]) : byte[] =
    let nb = Text.Encoding.UTF8.GetBytes name
    let out = Array.zeroCreate<byte> (2 + nb.Length + 4 + data.Length)
    out.[0] <- byte nb.Length; out.[1] <- byte (nb.Length >>> 8)
    Array.blit nb 0 out 2 nb.Length
    let lo = 2 + nb.Length
    out.[lo] <- byte data.Length; out.[lo + 1] <- byte (data.Length >>> 8)
    out.[lo + 2] <- byte (data.Length >>> 16); out.[lo + 3] <- byte (data.Length >>> 24)
    Array.blit data 0 out (lo + 4) data.Length
    out

let private relay (name: string) (data: byte[]) =
    lock gate (fun () ->
        if agents.Count = 0 then
            printfn "[filedrop] %s (%d bytes) dropped — no agent connected" name data.Length
        else
            let msg = frame name data
            let dead = ResizeArray<int>()
            for fd in agents do if not (writeAll fd msg) then dead.Add fd
            for fd in dead do (try Native.close fd |> ignore with _ -> ()); agents.Remove fd |> ignore
            printfn "[filedrop] relayed %s (%d bytes)" name data.Length)

let fileBegin (id: uint32) (name: string) (_size: int) =
    lock gate (fun () -> pending.[id] <- { Name = sanitize name; Buf = List<byte>() })

let fileChunk (id: uint32) (bytes: byte[]) =
    lock gate (fun () -> match pending.TryGetValue id with | true, p -> p.Buf.AddRange bytes | _ -> ())

let fileEnd (id: uint32) =
    let toSend =
        lock gate (fun () ->
            match pending.TryGetValue id with
            | true, p -> pending.Remove id |> ignore; Some(p.Name, p.Buf.ToArray())
            | _ -> None)
    match toSend with Some(n, d) -> relay n d | None -> ()

/// Create the relay socket + a background accept loop. Best-effort.
let start () =
    try
        let runtimeDir =
            match Environment.GetEnvironmentVariable "XDG_RUNTIME_DIR" with
            | null | "" -> "/tmp"
            | d -> d
        let path = IO.Path.Combine(runtimeDir, "composit-files.sock")
        Native.unlink path |> ignore
        let fd = Native.socket(Native.AF_UNIX, Native.SOCK_STREAM ||| Native.SOCK_CLOEXEC, 0)
        if fd < 0 then failwith "socket()"
        let mutable sa = Native.SockaddrUn()
        sa.SunFamily <- uint16 Native.AF_UNIX
        sa.SunPath <- path
        if Native.bind(fd, &sa, 110) < 0 then Native.close fd |> ignore; failwithf "bind %s" path
        if Native.listen(fd, 8) < 0 then Native.close fd |> ignore; failwith "listen()"
        SocketPath <- path
        let t =
            Thread(fun () ->
                let mutable go = true
                while go do
                    let afd = Native.accept4(fd, 0n, 0n, Native.SOCK_CLOEXEC)
                    if afd >= 0 then
                        lock gate (fun () -> agents.Add afd)
                        printfn "[filedrop] agent connected"
                    else go <- false)
        t.IsBackground <- true
        t.Start()
        printfn "[filedrop] relay socket at %s" path
    with ex ->
        printfn "[filedrop] disabled: %s" ex.Message
