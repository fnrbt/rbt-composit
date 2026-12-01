/// Launches rootless Xwayland and transfers its WM socket once startup completes.
module Composit.Xwayland

open System
open System.Diagnostics
open System.Runtime.InteropServices

module private Native =
    [<DllImport("libc", SetLastError = true)>]
    extern int socketpair(int domain, int ``type``, int protocol, int[] sv)
    [<DllImport("libc", SetLastError = true)>]
    extern int pipe2(int[] fds, int flags)
    [<DllImport("libc", SetLastError = true)>]
    extern int fcntl(int fd, int cmd, int arg)
    [<DllImport("libc", SetLastError = true, EntryPoint = "read")>]
    extern int64 read(int fd, byte[] buf, unativeint count)
    [<DllImport("libc", SetLastError = true)>]
    extern int close(int fd)

let [<Literal>] private AF_UNIX = 1
let [<Literal>] private SOCK_STREAM = 1
let [<Literal>] private CLOEXEC = 0x80000
let [<Literal>] private F_GETFD = 1
let [<Literal>] private F_SETFD = 2
let [<Literal>] private FD_CLOEXEC = 1
let [<Literal>] private EINTR = 4

let mutable private wmFd = -1
let mutable private reportedDisplay: string = null
let mutable Proc: Process option = None

let private clearCloexec (fd: int) =
    let flags = Native.fcntl(fd, F_GETFD, 0)
    if flags < 0 || Native.fcntl(fd, F_SETFD, flags &&& ~~~FD_CLOEXEC) < 0 then
        failwith "could not clear close-on-exec"

let private closeFd fd =
    if fd >= 0 then Native.close fd |> ignore

/// Take the ready WM descriptor exactly once; the recipient owns its close.
let takeReadyWmFd () =
    if wmFd < 0 then None
    else
        match System.Threading.Volatile.Read(&reportedDisplay) with
        | null -> None
        | display ->
            let fd = wmFd
            wmFd <- -1
            if display = "" then
                closeFd fd
                None
            else
                Environment.SetEnvironmentVariable("DISPLAY", display)
                printfn "[xwayland] started on DISPLAY=%s; starting X11 WM half" display
                Some fd

let stop () =
    closeFd wmFd
    wmFd <- -1
    match Proc with
    | Some p ->
        Proc <- None
        try
            if not p.HasExited then
                try p.Kill() with :? InvalidOperationException -> ()
        finally
            p.Dispose()
    | None -> ()

/// Spawn Xwayland. Requires WAYLAND_DISPLAY to already point at the compositor.
/// The display number is learned asynchronously; call takeReadyWmFd on the main loop.
let start () : bool =
    let sv = [| -1; -1 |]
    let dp = [| -1; -1 |]
    let closeEnd (pair: int[]) index =
        closeFd pair.[index]
        pair.[index] <- -1
    let openChild () =
        if Native.socketpair(AF_UNIX, SOCK_STREAM ||| CLOEXEC, 0, sv) <> 0 then failwith "socketpair failed"
        if Native.pipe2(dp, CLOEXEC) <> 0 then failwith "pipe2 failed"
        // Only the child's WM socket and the display write end cross exec.
        let wmX, dispWrite = sv.[1], dp.[1]
        clearCloexec wmX
        clearCloexec dispWrite
        let psi = ProcessStartInfo("Xwayland")
        psi.ArgumentList.Add "-rootless"
        // -shm makes Xwayland pass window buffers as wl_shm instead of dmabuf. Default on:
        // glamor's pixmap→dmabuf export fails on the NVIDIA proprietary stack here ("Error
        // getting buffer"), so dmabuf yields blank windows; shm reliably presents them and
        // is fine for the streaming path. Opt into the glamor/dmabuf (zero-copy) path with
        // COMPOSIT_XWAYLAND_GLAMOR=1 on hosts where the export works.
        let useShm = Environment.GetEnvironmentVariable "COMPOSIT_XWAYLAND_GLAMOR" <> "1"
        if useShm then psi.ArgumentList.Add "-shm"
        (match Environment.GetEnvironmentVariable "COMPOSIT_XWAYLAND_VERBOSE" with
         | null | "" -> ()
         | v -> psi.ArgumentList.Add "-verbose"; psi.ArgumentList.Add v)
        psi.ArgumentList.Add "-terminate"
        psi.ArgumentList.Add "-wm"
        psi.ArgumentList.Add(string wmX)
        psi.ArgumentList.Add "-displayfd"
        psi.ArgumentList.Add(string dispWrite)
        psi.UseShellExecute <- false
        // Steer Xwayland's glamor onto the NVIDIA GBM/EGL stack (libnvidia-egl-gbm),
        // which the compositor already uses successfully. Without this, glamor lands on
        // Mesa for the proprietary-bound NVIDIA GPU and fails ("driver (null)"/DRI2), so
        // Xwayland never creates window surfaces. Opt out with COMPOSIT_XWAYLAND_NO_NVIDIA=1.
        if not useShm && Environment.GetEnvironmentVariable "COMPOSIT_XWAYLAND_NO_NVIDIA" <> "1" then
            let setIfUnset k v = if String.IsNullOrEmpty(Environment.GetEnvironmentVariable k) then psi.Environment.[k] <- v
            setIfUnset "GBM_BACKEND" "nvidia-drm"
            setIfUnset "__GLX_VENDOR_LIBRARY_NAME" "nvidia"
            setIfUnset "__EGL_VENDOR_LIBRARY_FILENAMES" "/usr/share/glvnd/egl_vendor.d/10_nvidia.json"
        Proc <- Some(Process.Start psi)
        closeEnd sv 1
        closeEnd dp 1

        // Xwayland reports its display after completing the Wayland handshake,
        // which needs the main loop to run while the display pipe is read.
        let dispRead = dp.[0]
        let t =
            System.Threading.Thread(fun () ->
                // Xwayland may write the number and newline separately. Closing
                // after the first read can give the newline write a fatal EPIPE.
                let digit = Array.zeroCreate<byte> 1
                let mutable number = 0
                let mutable count = 0
                let mutable finished = false
                let mutable valid = false
                try
                    while not finished do
                        let n = Native.read(dispRead, digit, 1un)
                        if n = 1L then
                            let b = digit.[0]
                            if b = 10uy then
                                valid <- count > 0
                                finished <- true
                            elif b >= 48uy && b <= 57uy && count < 9 then
                                number <- number * 10 + int b - 48
                                count <- count + 1
                            else finished <- true
                        elif n = 0L || Marshal.GetLastPInvokeError() <> EINTR then
                            finished <- true
                finally
                    closeFd dispRead
                if not valid then printfn "[xwayland] Xwayland did not report a display"
                System.Threading.Volatile.Write(&reportedDisplay, if valid then ":" + string number else ""))
        t.IsBackground <- true
        t.Start()
        dp.[0] <- -1
        wmFd <- sv.[0]
        sv.[0] <- -1
    try
        try
            openChild ()
            true
        with ex ->
            stop ()
            printfn "[xwayland] failed to start: %s" ex.Message
            false
    finally
        closeEnd sv 0
        closeEnd sv 1
        closeEnd dp 0
        closeEnd dp 1
