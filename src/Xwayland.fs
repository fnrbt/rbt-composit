/// XWayland launcher (first milestone). Spawns rootless Xwayland connected to
/// our compositor as a Wayland client, learns its X display via -displayfd, and
/// holds the WM socket for the (not-yet-implemented) X11 window-manager half.
///
/// STATUS: launcher only. X clients can connect to the Xwayland server, but the
/// X11 WM half — connecting on `WmFd` via xcb, selecting SubstructureRedirect on
/// the root, handling MapRequest/ConfigureRequest, and associating each X window
/// with its wl_surface via the WL_SURFACE_ID/WL_SURFACE_SERIAL property — is the
/// large remaining piece. Without it, X windows' wl_surfaces exist but aren't
/// mapped into the scene. Also pending: X11↔Wayland selection/clipboard bridge.
module Composit.Xwayland

open System
open System.Diagnostics
open System.Runtime.InteropServices

module private Native =
    [<DllImport("libc", SetLastError = true)>]
    extern int socketpair(int domain, int ``type``, int protocol, int[] sv)
    [<DllImport("libc", SetLastError = true)>]
    extern int pipe(int[] fds)
    [<DllImport("libc", SetLastError = true)>]
    extern int fcntl(int fd, int cmd, int arg)
    [<DllImport("libc", SetLastError = true, EntryPoint = "read")>]
    extern int64 read(int fd, byte[] buf, unativeint count)
    [<DllImport("libc", SetLastError = true)>]
    extern int close(int fd)

let [<Literal>] private AF_UNIX = 1
let [<Literal>] private SOCK_STREAM = 1
let [<Literal>] private F_GETFD = 1
let [<Literal>] private F_SETFD = 2
let [<Literal>] private FD_CLOEXEC = 1

/// Compositor side of the WM socketpair — input to the xcb-based X11 WM.
let mutable WmFd = -1
let mutable Display = ""
let mutable Proc: Process option = None
/// Set true once Xwayland has reported its display (i.e. it is up and has sent
/// the X setup on WmFd). The main loop starts the WM half once this flips.
let mutable Ready = false

let private clearCloexec (fd: int) =
    let flags = Native.fcntl(fd, F_GETFD, 0)
    Native.fcntl(fd, F_SETFD, flags &&& ~~~FD_CLOEXEC) |> ignore

/// Spawn Xwayland. Requires WAYLAND_DISPLAY to already point at the compositor.
/// Returns true if it started and reported an X display (sets DISPLAY).
let start () : bool =
    try
        let sv = Array.zeroCreate<int> 2
        if Native.socketpair(AF_UNIX, SOCK_STREAM, 0, sv) <> 0 then failwith "socketpair failed"
        let wmComp, wmX = sv.[0], sv.[1]
        let dp = Array.zeroCreate<int> 2
        if Native.pipe dp <> 0 then failwith "pipe failed"
        let dispRead, dispWrite = dp.[0], dp.[1]
        // The child must inherit the X-side WM fd and the displayfd write end.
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
        Native.close dispWrite |> ignore         // close our copy → read sees the child's write
        WmFd <- wmComp

        // Read the display number OFF-thread: Xwayland only reports it once it has
        // completed its Wayland handshake with us, which needs our main loop to be
        // running — so blocking here would deadlock startup.
        let t =
            System.Threading.Thread(fun () ->
                let buf = Array.zeroCreate<byte> 16
                let n = int (Native.read(dispRead, buf, 16un))
                Native.close dispRead |> ignore
                if n > 0 then
                    let num = Text.Encoding.ASCII.GetString(buf, 0, n).Trim()
                    Display <- ":" + num
                    Environment.SetEnvironmentVariable("DISPLAY", Display)
                    Ready <- true
                    printfn "[xwayland] started on DISPLAY=%s (wm fd=%d); starting X11 WM half" Display wmComp
                else
                    printfn "[xwayland] Xwayland did not report a display")
        t.IsBackground <- true
        t.Start()
        true
    with ex ->
        printfn "[xwayland] failed to start: %s" ex.Message
        false
