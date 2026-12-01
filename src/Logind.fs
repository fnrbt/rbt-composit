/// logind (org.freedesktop.login1) session control and device handover.
///
/// Replaces two hacks at once: the `sudo setfacl` ACLs on /dev/dri + /dev/input,
/// and "Ctrl+Alt+Fn exits the compositor" as the only way off the seat. logind
/// opens the devices for us (Session.TakeDevice), keeps DRM master while our VT
/// is active, and drives VT switching: it revokes the devices (PauseDevice),
/// waits for our acknowledgement (PauseDeviceComplete), switches, then hands the
/// devices back (ResumeDevice).
///
/// libinput's open_restricted must return an fd *synchronously*, and it is
/// reached from inside our own ResumeDevice handler (signal -> libinput_resume ->
/// open_restricted). DbusConnection.CallSync handles exactly that: it works
/// before and after the bus joins the event loop, and from inside a dispatch
/// callback, queueing whatever else arrives for dispatch afterwards. So
/// TakeDevice is simply called on demand, whenever libinput or the DRM backend
/// asks for a device.
///
/// The ResumeDevice fd stash is kept as an optimisation, and because it is not
/// optional: logind's TakeDevice refuses a device we already hold
/// (org.freedesktop.login1.DeviceIsTaken), and across a VT switch we still hold
/// every device even though libinput_suspend dropped its fds. `held` tracks that,
/// so we only ever TakeDevice something logind does not already count as ours.
///
/// If anything fails — no logind, no seat, another compositor already holds
/// control of this session — tryOpen returns None and every caller falls back to
/// opening the device nodes directly, which is what VMs, containers and the
/// headless/streaming paths do anyway.
module Composit.Logind

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open Composit.EventLoop
open Composit.Dbus.Types
open Composit.Dbus.Connection

let [<Literal>] private Service = "org.freedesktop.login1"
let [<Literal>] private ManagerPath = "/org/freedesktop/login1"
let [<Literal>] private ManagerIface = "org.freedesktop.login1.Manager"
let [<Literal>] private SessionIface = "org.freedesktop.login1.Session"
let [<Literal>] private SeatIface = "org.freedesktop.login1.Seat"
let [<Literal>] private PropsIface = "org.freedesktop.DBus.Properties"
let [<Literal>] private BusName = "org.freedesktop.DBus"
let [<Literal>] private BusPath = "/org/freedesktop/DBus"

module private Native =
    [<DllImport("libc", SetLastError = true, EntryPoint = "open")>]
    extern int libc_open(string path, int flags)

    [<DllImport("libc", SetLastError = true, EntryPoint = "close")>]
    extern int libc_close(int fd)

    [<DllImport("libc", SetLastError = true, EntryPoint = "ioctl")>]
    extern int ioctl_int(int fd, uint64 request, int arg)

    [<DllImport("libc", SetLastError = true, EntryPoint = "stat")>]
    extern int libc_stat(string path, byte[] buf)

    [<DllImport("libc")>]
    extern uint32 geteuid()

    let O_RDWR = 2
    let O_CLOEXEC = 0x80000
    let VT_ACTIVATE = 0x5606UL
    let VT_WAITACTIVE = 0x5607UL

/// (major, minor) of a device node. Read out of sysfs first — no libc struct
/// layout assumptions — falling back to stat(2) for anything not in
/// /sys/class/{drm,input}.
let deviceNumber (path: string) : (uint32 * uint32) option =
    let name = IO.Path.GetFileName path
    let fromSys =
        [ sprintf "/sys/class/drm/%s/dev" name
          sprintf "/sys/class/input/%s/dev" name ]
        |> List.tryPick (fun p ->
            try
                if IO.File.Exists p then
                    match (IO.File.ReadAllText p).Trim().Split(':') with
                    | [| a; b |] -> Some(uint32 a, uint32 b)
                    | _ -> None
                else None
            with _ -> None)
    match fromSys with
    | Some mm -> Some mm
    | None ->
        // struct stat on x86-64: st_rdev sits at offset 40.
        let buf = Array.zeroCreate<byte> 160
        if Native.libc_stat(path, buf) <> 0 then None
        else
            let rdev = BitConverter.ToUInt64(buf, 40)
            let major = uint32 (((rdev >>> 8) &&& 0xfffUL) ||| ((rdev >>> 32) &&& ~~~0xfffUL))
            let minor = uint32 ((rdev &&& 0xffUL) ||| ((rdev >>> 12) &&& ~~~0xffUL))
            Some(major, minor)

/// close(2) on an fd handed to us by logind (the redundant DRM fd that comes with
/// ResumeDevice, mostly).
let closeFd (fd: int) = Native.libc_close fd |> ignore

/// Last-resort VT switch when the seat object refuses (or there is no seat):
/// VT_ACTIVATE on the controlling terminal. Needs write access to the VT, which
/// the session leader has.
let private vtActivate (vt: uint32) =
    let fd =
        let a = Native.libc_open("/dev/tty", Native.O_RDWR ||| Native.O_CLOEXEC)
        if a >= 0 then a else Native.libc_open("/dev/tty0", Native.O_RDWR ||| Native.O_CLOEXEC)
    if fd < 0 then printfn "[logind] VT_ACTIVATE: no tty to switch on"
    else
        if Native.ioctl_int(fd, Native.VT_ACTIVATE, int vt) <> 0 then
            printfn "[logind] VT_ACTIVATE(%d) failed (errno %d)" vt (Marshal.GetLastWin32Error())
        else Native.ioctl_int(fd, Native.VT_WAITACTIVE, int vt) |> ignore
        Native.libc_close fd |> ignore

/// Our logind session, after TakeControl. Owns the devices logind opened for us.
type LogindSession internal (conn: DbusConnection, loop: IoUringEventLoop,
                             sessionId: string, sessionPath: string,
                             seatId: string, seatPath: string,
                             vtNr: uint32, activeAtStart: bool) =
    let mutable started = false
    let mutable active = activeAtStart
    /// fd -> (major, minor) for every device logind opened for us.
    let taken = Dictionary<int, uint32 * uint32>()
    /// Devices logind handed back in ResumeDevice, parked until libinput asks for
    /// them again (libinput_resume -> open_restricted).
    let resumed = Dictionary<uint32 * uint32, int>()
    /// Devices logind still counts as ours: TakeDevice'd and not yet
    /// ReleaseDevice'd. A device stays here across a suspend even though we hold no
    /// fd for it, because logind reopens it for us. TakeDevice on one of these
    /// fails with DeviceIsTaken, so it is the guard against re-taking.
    let held = HashSet<uint32 * uint32>()
    let trace = Environment.GetEnvironmentVariable "COMPOSIT_LOGIND_TRACE" = "1"
    let tr fmt = Printf.kprintf (fun m -> if trace then printfn "[logind-trace %s] %s" (DateTime.Now.ToString "HH:mm:ss.fff") m) fmt
    /// While set, close_restricted keeps the device taken: libinput_suspend closes
    /// every fd, but logind still owns the device and will resume it for us.
    let mutable suspending = false

    let forget (major: uint32) (minor: uint32) =
        held.Remove((major, minor)) |> ignore
        match resumed.TryGetValue((major, minor)) with
        | true, fd -> Native.libc_close fd |> ignore; resumed.Remove((major, minor)) |> ignore
        | _ -> ()
        taken
        |> Seq.filter (fun kv -> kv.Value = (major, minor))
        |> Seq.map (fun kv -> kv.Key)
        |> List.ofSeq
        |> List.iter (fun fd -> taken.Remove fd |> ignore)

    member _.SessionId = sessionId
    member _.SessionPath = sessionPath
    member _.SeatId = seatId
    member _.VtNr = vtNr
    member _.Active = active
    member _.Started = started

    /// PauseDevice(major, minor, "pause" | "force" | "gone"). "pause" must be
    /// acknowledged with PauseDeviceComplete once we have stopped using the device
    /// — the VT switch is blocked until every taken device has acked.
    member val OnPause: (uint32 -> uint32 -> string -> unit) = (fun _ _ _ -> ()) with get, set
    /// ResumeDevice(major, minor, fd). For DRM the fd refers to the same open file
    /// description we already hold (logind re-set master on it), so it can simply
    /// be closed; for evdev it is a freshly opened replacement.
    member val OnResume: (uint32 -> uint32 -> int -> unit) = (fun _ _ _ -> ()) with get, set
    /// The session's Active property flipped (our VT became/stopped being the
    /// foreground one). Fired after the matching Pause/ResumeDevice signals.
    member val OnActiveChanged: (bool -> unit) = (fun _ -> ()) with get, set

    /// Session.TakeDevice(major, minor) -> (fd, inactive). Synchronous, and valid
    /// at any time — including from inside a signal handler, which is where
    /// libinput's open_restricted reaches it after a VT switch.
    member _.TakeDevicePath(path: string) : Result<int * bool, string> =
        match deviceNumber path with
        | None -> Error(sprintf "no device number for %s" path)
        | Some (major, minor) when held.Contains((major, minor)) ->
            // logind would answer DeviceIsTaken. Whoever wants a second fd for a
            // device we already hold has to open it itself.
            Error(sprintf "%s is already taken from logind" path)
        | Some (major, minor) ->
            match conn.CallSync(Service, sessionPath, SessionIface, "TakeDevice",
                                [ DU32 major; DU32 minor ], timeoutMs = 5000) with
            | Ok [ DFd fd; DBool inactive ] ->
                taken.[int fd] <- (major, minor)
                held.Add((major, minor)) |> ignore
                Ok(int fd, inactive)
            | Ok other -> Error(sprintf "TakeDevice %s: unexpected reply %A" path other)
            | Error e -> Error e

    /// Park an fd logind pushed in ResumeDevice until libinput reopens the device.
    member _.StashResumedFd(major: uint32, minor: uint32, fd: int) =
        match resumed.TryGetValue((major, minor)) with
        | true, old -> Native.libc_close old |> ignore
        | _ -> ()
        resumed.[(major, minor)] <- fd
        tr "stash %d:%d fd %d (stash=%d)" major minor fd resumed.Count

    /// libinput's open_restricted. Serves the fd logind pushed to us on resume if
    /// there is one — that is the VT-switch path and costs no round trip — else
    /// TakeDevices the device then and there. -1 means "not ours", which makes
    /// libinput open(2) the node itself; with a live logind session that only
    /// happens for a node logind refused (not on our seat) or one we already hold.
    member this.OpenForLibinput(path: string) : int =
        match deviceNumber path with
        | None -> -1
        | Some mm ->
            match resumed.TryGetValue mm with
            | true, fd ->
                resumed.Remove mm |> ignore
                taken.[fd] <- mm
                tr "open %s -> stashed fd %d" path fd
                fd
            | _ ->
                match this.TakeDevicePath path with
                | Ok (fd, inactive) ->
                    tr "open %s -> TakeDevice fd %d inactive=%b" path fd inactive
                    if inactive then printfn "[logind] %s taken but inactive (session not on the foreground VT)" path
                    fd
                | Error e ->
                    printfn "[logind] TakeDevice %s failed (%s) — libinput will open(2) it" path e
                    -1

    /// After libinput_resume: whatever logind pushed back that libinput never asked
    /// for is a device we no longer use. Close the fd and hand the device back, so
    /// logind stops counting it as ours (and the fd is not leaked one per VT switch).
    member _.ReleaseUnclaimedResumed() =
        if resumed.Count > 0 then
            let leftovers = [ for kv in resumed -> kv.Key, kv.Value ]
            resumed.Clear()
            for (major, minor), fd in leftovers do
                Native.libc_close fd |> ignore
                held.Remove((major, minor)) |> ignore
                match conn.CallSync(Service, sessionPath, SessionIface, "ReleaseDevice",
                                    [ DU32 major; DU32 minor ], timeoutMs = 2000) with
                | Ok _ -> ()
                | Error e -> printfn "[logind] ReleaseDevice %d:%d (unclaimed) failed: %s" major minor e
            printfn "[logind] gave back %d resumed device(s) libinput did not reopen" leftovers.Length

    /// Give a device back: closes the fd and ReleaseDevices it. Used both by
    /// libinput's close_restricted and by the DRM backend when it drops a card.
    /// Returns false when the fd was not one of ours (the caller closes it).
    member _.CloseDevice(fd: int) : bool =
        tr "close fd %d ours=%b suspending=%b" fd (taken.ContainsKey fd) suspending
        match taken.TryGetValue fd with
        | true, (major, minor) ->
            taken.Remove fd |> ignore
            Native.libc_close fd |> ignore
            // Mid-suspend the device stays ours: logind reopens it and pushes a
            // fresh fd in ResumeDevice when our VT comes back. Any other close is a
            // real unplug/removal, so give the device back.
            if not suspending then
                held.Remove((major, minor)) |> ignore
                match conn.CallSync(Service, sessionPath, SessionIface, "ReleaseDevice",
                                    [ DU32 major; DU32 minor ], timeoutMs = 2000) with
                | Ok _ -> ()
                | Error e -> printfn "[logind] ReleaseDevice %d:%d failed: %s" major minor e
            true
        | _ -> false

    /// Bracket a libinput_suspend so its close_restricted calls keep the devices.
    member _.BeginSuspend() = suspending <- true
    member _.EndSuspend() = suspending <- false

    /// Tell logind we have stopped touching the device, so the VT switch can go on.
    member _.PauseDeviceComplete(major: uint32, minor: uint32) =
        // Pure acknowledgement: logind's reply carries nothing, and waiting for it
        // inside the PauseDevice handler would only delay the VT switch.
        conn.Send(Service, sessionPath, SessionIface, "PauseDeviceComplete", [ DU32 major; DU32 minor ])

    /// Switch the seat to another VT. systemd has no Session.SwitchTo — the method
    /// lives on the seat object (verified with busctl introspect) — so this goes to
    /// Seat.SwitchTo(u), with the VT_ACTIVATE ioctl as a last resort.
    member _.SwitchTo(vt: uint32) =
        if seatPath = "" then vtActivate vt
        elif started then
            conn.Call(Service, seatPath, SeatIface, "SwitchTo", [ DU32 vt ], function
                | Ok _ -> ()
                | Error e ->
                    printfn "[logind] Seat.SwitchTo(%d) failed: %s — trying VT_ACTIVATE" vt e
                    vtActivate vt)
        else
            match conn.CallBlocking(Service, seatPath, SeatIface, "SwitchTo", [ DU32 vt ]) with
            | Ok _ -> ()
            | Error e ->
                printfn "[logind] Seat.SwitchTo(%d) failed: %s — trying VT_ACTIVATE" vt e
                vtActivate vt

    /// Drop control of the session; logind releases every device we took.
    member _.ReleaseControl() =
        try
            match conn.CallSync(Service, sessionPath, SessionIface, "ReleaseControl", [],
                                timeoutMs = 2000) with
            | Ok _ -> printfn "[logind] released session control"
            | Error e -> printfn "[logind] ReleaseControl failed: %s" e
            // logind drops every device with the control; none of them are ours now.
            held.Clear()
        with ex -> printfn "[logind] ReleaseControl failed: %s" ex.Message

    /// Subscribe to the session's device/active signals and join the event loop.
    /// TakeDevice/ReleaseDevice keep working afterwards (CallSync), so this may be
    /// called as soon as the handlers are wired up.
    member this.Start() =
        if started then () else
        // OnSignal's bus-side match rule is interface+member only; on the system bus
        // that makes PropertiesChanged a firehose. Swap each rule for one scoped to
        // logind and our session object — the local handler stays registered.
        let narrow (iface: string) (mem: string) =
            let broad = sprintf "type='signal',interface='%s',member='%s'" iface mem
            let tight =
                sprintf "type='signal',sender='%s',path='%s',interface='%s',member='%s'"
                    Service sessionPath iface mem
            conn.CallBlocking(BusName, BusPath, BusName, "AddMatch", [ DStr tight ]) |> ignore
            conn.CallBlocking(BusName, BusPath, BusName, "RemoveMatch", [ DStr broad ]) |> ignore

        // These run inside the connection's event-loop callback: a throw here would
        // escape into the io_uring dispatch and take the compositor with it.
        let safely (what: string) (f: unit -> unit) =
            try f () with ex -> printfn "[logind] %s handler failed: %s" what ex.Message
        let logindOwner =
            match conn.CallBlocking(BusName, BusPath, BusName, "GetNameOwner", [ DStr Service ]) with
            | Ok [ DStr owner ] -> Some owner
            | _ -> None
        let fromLogind (s: DBusSignal) = logindOwner.IsSome && s.Sender = logindOwner


        conn.OnSignal(Some SessionIface, Some "PauseDevice", fun s ->
            if s.Path = sessionPath && fromLogind s then
                match s.Body with
                | [ DU32 major; DU32 minor; DStr kind ] ->
                    safely "PauseDevice" (fun () -> this.OnPause major minor kind)
                    if kind = "gone" then forget major minor
                | _ -> ())
        narrow SessionIface "PauseDevice"

        conn.OnSignal(Some SessionIface, Some "ResumeDevice", fun s ->
            if s.Path = sessionPath && fromLogind s then
                match s.Body with
                | [ DU32 major; DU32 minor; DFd fd ] ->
                    safely "ResumeDevice" (fun () -> this.OnResume major minor (int fd))
                | _ -> ())
        narrow SessionIface "ResumeDevice"

        conn.OnSignal(Some PropsIface, Some "PropertiesChanged", fun s ->
            if s.Path = sessionPath && fromLogind s then
                match s.Body with
                | DStr iface :: DArray(_, changed) :: _ when iface = SessionIface ->
                    changed
                    |> List.tryPick (function
                        | DDictEntry(DStr "Active", DVariant(_, DBool b)) -> Some b
                        | _ -> None)
                    |> Option.iter (fun b ->
                        if b <> active then
                            active <- b
                            safely "Active" (fun () -> this.OnActiveChanged b))
                | _ -> ())
        narrow PropsIface "PropertiesChanged"

        conn.Start(loop)
        started <- true

/// The session that owns our devices once TakeControl has succeeded. None means
/// "no logind here" and every caller opens the device nodes itself.
let mutable current: LogindSession option = None

module Session =
    let private prop (conn: DbusConnection) (path: string) (name: string) =
        match conn.CallBlocking(Service, path, PropsIface, "Get", [ DStr SessionIface; DStr name ]) with
        | Ok [ DVariant(_, v) ] -> Some v
        | _ -> None

    /// VT currently in the foreground, from /sys/class/tty/tty0/active ("tty3").
    let private activeVtNr () =
        try
            let s = (IO.File.ReadAllText "/sys/class/tty/tty0/active").Trim()
            if s.StartsWith "tty" then
                match UInt32.TryParse(s.Substring 3) with
                | true, v -> v
                | _ -> 0u
            else 0u
        with _ -> 0u

    /// Last resort when neither XDG_SESSION_ID nor GetSessionByPID names a session:
    /// pick this user's own seated session. GetSessionByPID only works for processes
    /// inside a session-N.scope cgroup, and anything launched via `systemd-run
    /// --user` lands in user@.service instead - which is how the compositor is
    /// usually started. Ambiguity is refused rather than guessed at.
    let private scanForSession (conn: DbusConnection) : string option =
        match conn.CallBlocking(Service, ManagerPath, ManagerIface, "ListSessions", []) with
        | Ok [ DArray(_, rows) ] ->
            let uid = Native.geteuid()
            let seated =
                rows
                |> List.choose (function
                    | DStruct [ DStr id; DU32 u; DStr _; DStr seat; DPath path ] when u = uid && seat <> "" ->
                        match prop conn path "VTNr" with
                        | Some (DU32 vt) when vt > 0u -> Some(id, path, vt)
                        | _ -> None
                    | _ -> None)
            match seated with
            | [] -> None
            | [ (id, path, vt) ] ->
                printfn "[logind] no session for this pid — using our only seated session %s (vt%d)" id vt
                Some path
            | many ->
                let activeVt = activeVtNr ()
                match many |> List.filter (fun (_, _, vt) -> vt = activeVt) with
                | [ (id, path, vt) ] ->
                    printfn "[logind] no session for this pid — using session %s on the foreground vt%d" id vt
                    Some path
                | _ ->
                    printfn "[logind] no session for this pid and %d candidates (%s) — set XDG_SESSION_ID to pick one"
                        many.Length (many |> List.map (fun (id, _, vt) -> sprintf "%s:vt%d" id vt) |> String.concat " ")
                    None
        | _ -> None

    /// Connect to the system bus, find our session, and take control of its
    /// devices. None (with a printed reason) whenever that is not possible, in
    /// which case the caller keeps the direct-open behaviour.
    let tryOpen (loop: IoUringEventLoop) : LogindSession option =
        try
            let conn = DbusConnection.ConnectSystem()
            let sessionPath =
                let byEnv =
                    match Environment.GetEnvironmentVariable "XDG_SESSION_ID" with
                    | null | "" -> None
                    | id ->
                        match conn.CallBlocking(Service, ManagerPath, ManagerIface, "GetSession", [ DStr id ]) with
                        | Ok [ DPath p ] -> Some p
                        | _ -> None
                match byEnv with
                | Some p -> Some p
                | None ->
                    let pid = uint32 (Diagnostics.Process.GetCurrentProcess().Id)
                    match conn.CallBlocking(Service, ManagerPath, ManagerIface, "GetSessionByPID", [ DU32 pid ]) with
                    | Ok [ DPath p ] -> Some p
                    | _ -> scanForSession conn
            match sessionPath with
            | None ->
                conn.Close()
                printfn "[logind] no session for this process — using direct device access"
                None
            | Some sessionPath ->
                let sessionId = match prop conn sessionPath "Id" with Some (DStr s) -> s | _ -> "?"
                let seatId, seatPath =
                    match prop conn sessionPath "Seat" with
                    | Some (DStruct [ DStr id; DPath p ]) -> id, p
                    | _ -> "", ""
                let vtNr = match prop conn sessionPath "VTNr" with Some (DU32 v) -> v | _ -> 0u
                let active = match prop conn sessionPath "Active" with Some (DBool b) -> b | _ -> false
                if seatId = "" || vtNr = 0u then
                    conn.Close()
                    printfn "[logind] session %s has no seat/VT (seat=%s vt=%d) — using direct device access"
                        sessionId seatId vtNr
                    None
                else
                    let force = Environment.GetEnvironmentVariable "COMPOSIT_LOGIND_FORCE" = "1"
                    if force then printfn "[logind] COMPOSIT_LOGIND_FORCE=1 — stealing control of session %s" sessionId
                    match conn.CallBlocking(Service, sessionPath, SessionIface, "TakeControl", [ DBool force ]) with
                    | Error e ->
                        conn.Close()
                        printfn "[logind] TakeControl on session %s failed: %s" sessionId e
                        printfn "[logind] (another compositor controls this session; log in on a free VT, or set COMPOSIT_LOGIND_FORCE=1)"
                        None
                    | Ok _ ->
                        let s = LogindSession(conn, loop, sessionId, sessionPath, seatId, seatPath, vtNr, active)
                        current <- Some s
                        printfn "[logind] session %s on %s vt%d (active=%b) — logind opens the devices, Ctrl+Alt+Fn switches VTs"
                            sessionId seatId vtNr active
                        Some s
        with ex ->
            printfn "[logind] unavailable (%s) — using direct device access" ex.Message
            None
