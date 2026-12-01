/// Composit.Session — the in-process desktop session layer.
///
/// Runs INSIDE the compositor process, on the compositor's own io_uring event
/// loop, and wires the freedesktop services (Rbt.Freedesktop, over our
/// Rbt.Dbus) into the compositor through Composit.Desktop.Ports. This is
/// the "desktop component" that drives the compositor core: portals/session-
/// lock/idle/notifications all have to live in-process (a separate process
/// could only talk to the compositor as a Wayland client), so they hang off
/// the same loop here.
///
/// Everything is best-effort: if a bus is unreachable the compositor keeps
/// running standalone (the Ports defaults apply).
module Composit.Session

open Rbt.EventLoop.EventLoop
open Rbt.Dbus.Types
open Rbt.Dbus.Connection
open Rbt.Freedesktop

#nowarn "9"

/// Raw libc unix socket for the keyring-unlock channel. Raw fds (unlike .NET
/// Sockets, which carry their own epoll engine) can be polled by the io_uring
/// loop, so the unlock runs on the D-Bus thread.
module private UnixSock =
    open System.Runtime.InteropServices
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
    extern int64 read(int fd, byte[] buf, unativeint count)
    [<DllImport("libc", SetLastError = true)>]
    extern int close(int fd)
    [<DllImport("libc", SetLastError = true)>]
    extern int unlink(string pathname)

    /// Create a listening unix socket; returns the raw fd (or -1).
    let listenAt (path: string) : int =
        unlink path |> ignore
        let fd = socket(AF_UNIX, SOCK_STREAM ||| SOCK_CLOEXEC, 0)
        if fd < 0 then -1
        else
            let mutable sa = SockaddrUn()
            sa.SunFamily <- uint16 AF_UNIX
            sa.SunPath <- path
            if bind(fd, &sa, 110) < 0 || listen(fd, 4) < 0 then close fd |> ignore; -1 else fd

/// How the compositor wants to be notified of session events. The compositor
/// provides these; Session translates D-Bus traffic into them.
type SessionConfig =
    { OnNotification: Notifications.Notification -> unit
      OnLock: unit -> unit
      OnUnlock: unit -> unit
      OnPrepareForSleep: bool -> unit }

// Keep connections alive for the process lifetime.
let mutable private conns: DbusConnection list = []

/// Bring up the session: notifications on the session bus, logind signals on
/// the system bus, both serviced by `loop`.
let init (loop: IoUringEventLoop) (cfg: SessionConfig) =
    // Identify the desktop so apps' OnlyShowIn/NotShowIn + portal routing resolve.
    if System.String.IsNullOrEmpty(System.Environment.GetEnvironmentVariable "XDG_CURRENT_DESKTOP") then
        System.Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", "composit")

    // Native app launcher (COMPOSIT_SPAWN_NATIVE=1): run panel/launcher commands
    // as direct child processes via `sh -c` instead of the default `docker exec`
    // into the AI-server apps container. This is what makes the in-DE launcher
    // work on a real seat (the local DRM laptop, or the demo VM). Children
    // inherit WAYLAND_DISPLAY/XDG_RUNTIME_DIR from us, so they connect back.
    if System.Environment.GetEnvironmentVariable "COMPOSIT_SPAWN_NATIVE" = "1" then
        Composit.Desktop.Ports.current <-
            { Composit.Desktop.Ports.current with SpawnClient = Composit.Desktop.Ports.nativeSpawnLauncher }
        printfn "[session] native app launcher enabled (COMPOSIT_SPAWN_NATIVE=1)"

    // --- session bus: org.freedesktop.Notifications service ---
    try
        let session = DbusConnection.ConnectSession()
        match session.RequestName(Notifications.Name) with
        | Ok 1u -> printfn "[session] owning %s" Notifications.Name
        | Ok code -> printfn "[session] %s: not primary owner (code %d)" Notifications.Name code
        | Error e -> printfn "[session] RequestName failed: %s" e
        // Server registers its Export handler; it fires once we go async.
        Notifications.Server(session, cfg.OnNotification) |> ignore
        // xdg-desktop-portal Screenshot backend (captures the compositor frame).
        (match session.RequestName(Portal.BusName) with
         | Ok _ -> ()
         | Error e -> printfn "[session] portal name: %s" e)
        Portal.Server(session, fun () ->
            let path = sprintf "/tmp/composit-portal-%d.png" (System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            if Composit.Desktop.Ports.captureScreenshot path then Some path else None) |> ignore
        printfn "[session] portal Screenshot backend ready"
        // org.freedesktop.impl.portal.Settings — apps follow our dark/light + accent.
        let colorScheme () : uint32 = uint32 (Composit.Shell.Theme.currentColorScheme ())
        let accent () = Composit.Shell.Theme.currentAccent ()
        let settingsSrv = Portal.SettingsServer(session, colorScheme, accent)
        // Chain onto the existing onChanged (theme persistence) so apps get notified.
        let prevOnChanged = Composit.Shell.Theme.onChanged
        Composit.Shell.Theme.onChanged <- fun t ->
            prevOnChanged t
            settingsSrv.EmitColorScheme ()
            settingsSrv.EmitAccent ()
        printfn "[session] portal Settings backend ready (color-scheme=%d)" (colorScheme ())
        // org.freedesktop.impl.portal.OpenURI — open links/files in the default app.
        PortalOpenURI.Server(session) |> ignore
        printfn "[session] portal OpenURI backend ready"
        // org.freedesktop.impl.portal.FileChooser — Open/Save dialogs (builtin UI).
        PortalFileChooser.Server(session, fun (title, save, name) cont ->
            Composit.Desktop.Ports.requestFileChooser title save name cont) |> ignore
        printfn "[session] portal FileChooser backend ready"
        // org.freedesktop.impl.portal.Trash — sandboxed delete-to-trash.
        PortalTrash.Server(session, fun path ->
            match Composit.Xdg.Trash.trash path with Ok _ -> true | Error _ -> false) |> ignore
        // org.freedesktop.impl.portal.Wallpaper — "Set as wallpaper".
        PortalWallpaper.Server(session, fun (path, _target) -> Composit.Desktop.Ports.setWallpaper path) |> ignore
        // org.freedesktop.impl.portal.Background — background-run + autostart.
        PortalBackground.Server(session) |> ignore
        // org.freedesktop.impl.portal.GlobalShortcuts — app-registered hotkeys.
        PortalGlobalShortcuts.Server(session) |> ignore
        // org.freedesktop.impl.portal.Notification — sandboxed-app notifications → toasts.
        PortalNotification.Server(session,
            (fun (appId, _id, title, body) -> Composit.Applets.Toasts.push appId title body),
            (fun (_appId, _id) -> ())) |> ignore
        printfn "[session] portal Trash/Wallpaper/Background/GlobalShortcuts/Notification backends ready"
        // org.freedesktop.ScreenSaver + PowerManagement.Inhibit — keep-awake.
        (match session.RequestName Inhibit.ScreenSaverName with Ok _ -> () | Error e -> printfn "[session] ScreenSaver name: %s" e)
        (match session.RequestName Inhibit.PowerName with Ok _ -> () | Error e -> printfn "[session] PowerManagement name: %s" e)
        Inhibit.Server(session, fun count ->
            Composit.Applets.LockScreen.InhibitCount <- count
            printfn "[session] screensaver inhibitors: %d" count) |> ignore
        printfn "[session] ScreenSaver/Power inhibit backend ready"
        // Media transport keys → MPRIS players (the compositor captures the keys).
        Composit.Desktop.Ports.current <-
            { Composit.Desktop.Ports.current with MediaKey = fun action -> Mpris.command session action }
        printfn "[session] MPRIS media-key routing ready"
        // org.freedesktop.secrets — an encrypted, persistent, lockable keyring.
        // Exported unconditionally; we only become the system keyring if we win the
        // well-known name (else a real keyring like gnome-keyring stays primary).
        // The interactive unlock prompt reuses the builtin AuthPrompt overlay.
        let secretsSrv =
            Secrets.Server(session, fun cont ->
                Composit.Applets.AuthPrompt.show "Unlock the login keyring" cont)
        // (auto-unlock is applied after Start — unlock emits a signal, unsafe pre-Start)
        (match session.RequestName Secrets.Name with
         | Ok 1u -> printfn "[session] Secret Service (keyring) ready — primary owner (locked=%b)" secretsSrv.Locked
         | Ok _ -> printfn "[session] Secret Service exported (another keyring owns the well-known name)"
         | Error e -> printfn "[session] secrets name: %s" e)
        // org.kde.StatusNotifierWatcher — system tray; items render in the panel.
        (match session.RequestName StatusNotifier.WatcherName with
         | Ok 1u ->
             let watcher = StatusNotifier.Server(session, fun items -> Composit.Applets.Tray.update items)
             Composit.Applets.Tray.onActivate <- fun service -> watcher.Activate service
             session.OnSignal(Some "org.freedesktop.DBus", Some "NameOwnerChanged", fun sigMsg ->
                 match sigMsg.Body with
                 | [ DStr name; DStr _old; DStr newOwner ] when newOwner = "" -> watcher.OwnerLost name
                 | _ -> ())
             printfn "[session] StatusNotifierWatcher (system tray) ready"
         | Ok _ -> printfn "[session] StatusNotifierWatcher: another tray owns the name"
         | Error e -> printfn "[session] tray name: %s" e)
        session.Start(loop)
        conns <- session :: conns
        // Auto-unlock the keyring now that the connection is async (unlock emits a
        // PropertiesChanged signal, which must not happen during the blocking phase).
        (match System.Environment.GetEnvironmentVariable "COMPOSIT_KEYRING_PASSWORD" with
         | null | "" -> ()
         | pw -> if secretsSrv.Unlock pw then printfn "[session] keyring auto-unlocked (locked=%b)" secretsSrv.Locked)
        secretsSrv.EnableSignals ()   // runtime emits OK now; init-time emit suppressed
        // Keyring unlock socket: the PAM module (pam_composit_keyring.so) feeds the
        // login password here at session start. Serviced on the event loop so the
        // unlock runs on the same thread as the D-Bus connection.
        (try
            let runtimeDir = match System.Environment.GetEnvironmentVariable "XDG_RUNTIME_DIR" with null | "" -> "/tmp" | d -> d
            let sockPath = System.IO.Path.Combine(runtimeDir, "composit-keyring.sock")
            let lfd = UnixSock.listenAt sockPath
            if lfd < 0 then printfn "[session] keyring socket failed to listen"
            else
                let t =
                    System.Threading.Thread(fun () ->
                        let mutable go = true
                        while go do
                            let cfd = UnixSock.accept4(lfd, 0n, 0n, UnixSock.SOCK_CLOEXEC)
                            if cfd < 0 then go <- false
                            else
                                try
                                    let buf = Array.zeroCreate<byte> 1024
                                    let n = int (UnixSock.read(cfd, buf, unativeint buf.Length))
                                    if n > 0 then
                                        let pw = System.Text.Encoding.UTF8.GetString(buf, 0, n).Trim([| '\n'; '\r'; '\000' |])
                                        // One-shot at login; the D-Bus thread is quiet here.
                                        if secretsSrv.Unlock pw then printfn "[session] keyring unlocked via login socket (locked=%b)" secretsSrv.Locked
                                        else printfn "[session] keyring unlock via socket: wrong password"
                                finally UnixSock.close cfd |> ignore)
                t.IsBackground <- true
                t.Start()
                printfn "[session] keyring unlock socket at %s" sockPath
         with ex -> printfn "[session] keyring socket disabled: %s" ex.Message)
        printfn "[session] notifications service ready"
    with ex ->
        printfn "[session] session bus unavailable: %s\n%s" ex.Message ex.StackTrace

    // --- system bus: logind (lock / unlock / suspend) ---
    try
        let system = DbusConnection.ConnectSystem()
        let bus = "org.freedesktop.DBus"
        let busPath = "/org/freedesktop/DBus"
        let logindOwner =
            match system.CallBlocking(bus, busPath, bus, "GetNameOwner", [ DStr Login1.Service ]) with
            | Ok [ DStr owner ] -> Some owner
            | _ -> None
        let sessionPath =
            match Composit.Logind.current with
            | Some session -> Some session.SessionPath
            | None ->
                match system.CallBlocking(Login1.Service, Login1.ManagerPath, Login1.ManagerIface, "GetSessionByPID", [ DU32 0u ]) with
                | Ok [ DPath path ] -> Some path
                | _ ->
                    match System.Environment.GetEnvironmentVariable "XDG_SESSION_ID" with
                    | null | "" -> None
                    | id -> Login1.getSession system id |> Result.toOption
        let subscribe iface memberName path handler =
            system.OnSignal(Some iface, Some memberName, fun s ->
                if logindOwner.IsSome && s.Sender = logindOwner && s.Path = path then handler s.Body)
            let broad = sprintf "type='signal',interface='%s',member='%s'" iface memberName
            let tight = sprintf "type='signal',sender='%s',path='%s',interface='%s',member='%s'" Login1.Service path iface memberName
            system.CallBlocking(bus, busPath, bus, "AddMatch", [ DStr tight ]) |> ignore
            system.CallBlocking(bus, busPath, bus, "RemoveMatch", [ DStr broad ]) |> ignore
        sessionPath |> Option.iter (fun path ->
            subscribe Login1.SessionIface "Lock" path (fun _ -> cfg.OnLock())
            subscribe Login1.SessionIface "Unlock" path (fun _ -> cfg.OnUnlock()))
        subscribe Login1.ManagerIface "PrepareForSleep" Login1.ManagerPath (function
            | [ DBool before ] -> cfg.OnPrepareForSleep before
            | _ -> ())

        // Populate the System Settings applet's state from NetworkManager/UPower
        // (best-effort; before going async so we can use the blocking calls).
        (try
            let nm = NetworkManager.status system
            Wisp.Reactive.batch (fun () ->
                Composit.Applets.SystemState.NetworkState.Value <- NetworkManager.stateText nm.State
                Composit.Applets.SystemState.PrimaryKind.Value <- nm.PrimaryType
                Composit.Applets.SystemState.Connections.Value <-
                    nm.Active |> List.map (fun a -> ({ Name = a.Id; Kind = a.Type }: Composit.Applets.SystemState.NetConn)))
            printfn "[session] network: %s (%s), %d active" (NetworkManager.stateText nm.State) nm.PrimaryType nm.Active.Length
         with ex -> printfn "[session] NetworkManager query failed: %s" ex.Message)
        (try
            let bat = UPower.battery system
            if bat.Present then
                Composit.Applets.SystemState.Battery.Value <- Some(bat.Percent, UPower.stateText bat.State)
                printfn "[session] battery: %d%% (%s)" bat.Percent (UPower.stateText bat.State)
         with ex -> printfn "[session] UPower query failed: %s" ex.Message)
        // org.freedesktop.RealtimeKit1 — grant audio threads RT scheduling
        // (PipeWire/Pulse). Only effective if we win the name (else the system
        // rtkit keeps it). RequestName is blocking, so do it before Start.
        (match system.RequestName RealtimeKit.BusName with
         | Ok 1u ->
             let rk = RealtimeKit.Server(system)
             printfn "[session] RealtimeKit1 provider ready (maxRTPrio=%d minNice=%d)" rk.MaxRealtimePriority rk.MinNiceLevel
         | Ok _ -> printfn "[session] RealtimeKit1: system rtkit owns the name"
         | Error e -> printfn "[session] RealtimeKit1 name: %s" e)
        // power-profiles-daemon — surface the active power profile.
        (try
            match PowerProfiles.activeProfile system with
            | Some p ->
                Composit.Desktop.Ports.onPowerProfile p
                printfn "[session] power profile: %s (available: %s)" p (String.concat ", " (PowerProfiles.profiles system))
            | None -> ()
         with ex -> printfn "[session] power-profiles query failed: %s" ex.Message)
        // UDisks2 — removable media available to a Places UI.
        (try printfn "[session] removable volumes: %d" (UDisks2.volumes system).Length
         with ex -> printfn "[session] UDisks2 query failed: %s" ex.Message)

        system.Start(loop)
        conns <- system :: conns
        // Power menu → logind.
        Composit.Shell.Apps.DesktopPanel.onSuspend <- fun () -> Login1.suspend system
        Composit.Shell.Apps.DesktopPanel.onReboot <- fun () -> Login1.reboot system
        Composit.Shell.Apps.DesktopPanel.onPowerOff <- fun () -> Login1.powerOff system
        printfn "[session] logind signals subscribed"

        // Polkit authentication agent: privileged-action prompts appear in-session.
        let sessionId =
            match System.Environment.GetEnvironmentVariable "XDG_SESSION_ID" with
            | null | "" -> "" | s -> s
        if sessionId <> "" then
            let agent = Polkit.Server(system, sessionId, fun msg cont ->
                Composit.Applets.AuthPrompt.show msg cont)
            agent.Register(fun result ->
                match result with
                | Ok () -> printfn "[session] polkit agent registered OK (session %s)" sessionId
                | Error e -> printfn "[session] polkit agent registration failed (session %s): %s" sessionId e)
        else printfn "[session] polkit agent skipped (no XDG_SESSION_ID)"
    with ex ->
        printfn "[session] logind unavailable: %s" ex.Message

    // XDG autostart: launch session-start apps (tray apps, agents, etc.) now that
    // the Wayland socket + services are up. Gated so headless tests stay clean.
    if System.Environment.GetEnvironmentVariable "COMPOSIT_NO_AUTOSTART" <> "1" then
        try
            let n = Autostart.run ()
            printfn "[session] autostart: launched %d entries" n
        with ex -> printfn "[session] autostart failed: %s" ex.Message

    printfn "[session] desktop session initialized"
