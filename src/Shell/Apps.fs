/// Built-in utility applications
module Composit.Shell.Apps

open System
open System.IO
open Rbt.Renderer
open Wisp.Layout
open Wisp.Reactive
open Composit.Compositor

module Toasts = Composit.Applets.Toasts
module Tray = Composit.Applets.Tray
module Toolkit = Composit.Applets.Toolkit
module SystemState = Composit.Applets.SystemState
module Volume = Composit.Applets.Volume

let private colorSwatch color =
    canvas 16.0 16.0 (fun x y w h -> [ FillRect(rect x y w h, color) ])

let private applyTheme theme =
    Theme.setTheme theme
    Composit.WindowDecorations.syncFromTheme ()

// =============================================================================
// Clock App
// =============================================================================

module Clock =
    let private time = signal DateTime.Now

    let tick () =
        let now = DateTime.Now
        if now.Ticks / TimeSpan.TicksPerSecond <> time.Peek().Ticks / TimeSpan.TicksPerSecond then
            time.Value <- now

    let view () =
        let t = Toolkit.theme ()
        Toolkit.panel
            (Toolkit.vstack 8.0
                [ Toolkit.sectionLabel "Clock"
                  Toolkit.separator ()
                  columnA MStart CCenter 4.0
                      [ Toolkit.textf 48.0 t.TextColor true (fun () -> time.Value.ToString("HH:mm:ss"))
                        Toolkit.textf 16.0 t.TextDimColor false (fun () -> time.Value.ToString("dddd, MMMM d")) ] ])

// =============================================================================
// System Monitor App
// =============================================================================

module SystemMonitor =
    /// System stats
    type Stats = {
        CpuUsage: float
        MemUsed: int64
        MemTotal: int64
        Uptime: TimeSpan
    }

    let stats = signal {
        CpuUsage = 0.0
        MemUsed = 0L
        MemTotal = 1L
        Uptime = TimeSpan.Zero
    }

    // For CPU calculation
    let mutable private lastCpuIdle = 0L
    let mutable private lastCpuTotal = 0L

    /// Read /proc/stat for CPU usage
    let private readCpuUsage () =
        try
            let line = File.ReadAllLines("/proc/stat").[0]
            let parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            if parts.Length >= 5 then
                let user = int64 parts.[1]
                let nice = int64 parts.[2]
                let system = int64 parts.[3]
                let idle = int64 parts.[4]
                let total = user + nice + system + idle

                let idleDiff = idle - lastCpuIdle
                let totalDiff = total - lastCpuTotal

                lastCpuIdle <- idle
                lastCpuTotal <- total

                if totalDiff > 0L then
                    float (totalDiff - idleDiff) / float totalDiff
                else 0.0
            else 0.0
        with _ -> 0.0

    /// Read /proc/meminfo for memory usage
    let private readMemory () =
        try
            let lines = File.ReadAllLines("/proc/meminfo")
            let parse (line: string) =
                let parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                if parts.Length >= 2 then int64 parts.[1] * 1024L else 0L

            let total = lines |> Array.find (fun l -> l.StartsWith("MemTotal:")) |> parse
            let free = lines |> Array.find (fun l -> l.StartsWith("MemFree:")) |> parse
            let buffers = lines |> Array.tryFind (fun l -> l.StartsWith("Buffers:")) |> Option.map parse |> Option.defaultValue 0L
            let cached = lines |> Array.tryFind (fun l -> l.StartsWith("Cached:")) |> Option.map parse |> Option.defaultValue 0L

            (total - free - buffers - cached, total)
        with _ -> (0L, 1L)

    /// Read /proc/uptime
    let private readUptime () =
        try
            let content = File.ReadAllText("/proc/uptime")
            let seconds = float (content.Split(' ').[0])
            TimeSpan.FromSeconds(seconds)
        with _ -> TimeSpan.Zero

    /// Update stats (call this periodically)
    let tick () =
        let cpu = readCpuUsage()
        let (memUsed, memTotal) = readMemory()
        let uptime = readUptime()
        stats.Value <- {
            CpuUsage = cpu
            MemUsed = memUsed
            MemTotal = memTotal
            Uptime = uptime
        }

    /// Format bytes as human-readable
    let formatBytes (bytes: int64) =
        if bytes < 1024L then sprintf "%dB" bytes
        elif bytes < 1024L * 1024L then sprintf "%.1fKB" (float bytes / 1024.0)
        elif bytes < 1024L * 1024L * 1024L then sprintf "%.1fMB" (float bytes / 1024.0 / 1024.0)
        else sprintf "%.1fGB" (float bytes / 1024.0 / 1024.0 / 1024.0)

    /// Format uptime
    let formatUptime (ts: TimeSpan) =
        if ts.TotalDays >= 1.0 then sprintf "%dd %02d:%02d:%02d" (int ts.TotalDays) ts.Hours ts.Minutes ts.Seconds
        else sprintf "%02d:%02d:%02d" (int ts.TotalHours) ts.Minutes ts.Seconds

    let view () =
        let t = Toolkit.theme ()
        let cpu () = stats.Value.CpuUsage
        let usageColor () =
            let v = cpu ()
            if v > 0.8 then t.ErrorColor elif v > 0.5 then t.WarningColor else t.SuccessColor
        let memory () =
            let s = stats.Value
            if s.MemTotal > 0L then float s.MemUsed / float s.MemTotal else 0.0
        Toolkit.panel
            (Toolkit.vstack 10.0
                [ Toolkit.sectionLabel "System Monitor"
                  Toolkit.separator ()
                  Toolkit.vstack 4.0
                      [ Toolkit.infoRowWith (Toolkit.labelBold "CPU")
                            (switchBy usageColor id (fun c ->
                                Toolkit.textf 14.0 c false (fun () -> sprintf "%.0f%%" (cpu () * 100.0))))
                        Toolkit.progress 12.0 cpu usageColor ]
                  Toolkit.vstack 4.0
                      [ Toolkit.infoRowWith (Toolkit.labelBold "Memory")
                            (Toolkit.labelf (fun () ->
                                let s = stats.Value
                                sprintf "%s / %s" (formatBytes s.MemUsed) (formatBytes s.MemTotal)))
                        Toolkit.progress 12.0 memory (fun () -> t.PrimaryColor) ]
                  Toolkit.infoRowf "Uptime" (fun () -> formatUptime stats.Value.Uptime) ])

// =============================================================================
// App Window - Container for built-in apps
// =============================================================================

type AppWindow = {
    Title: string
    mutable X: int
    mutable Y: int
    mutable Width: int
    mutable Height: int
    mutable Visible: bool
    /// Stable retained root. The compositor lays out, dispatches and paints it.
    Root: Element
    /// Releases the reactive bindings when the window is permanently removed.
    Dispose: unit -> unit
    mutable NeedsRedraw: bool
    /// Per-window decoration theme override (None = use runtime decoration rules)
    mutable DecorationTheme: Theme.Theme option
}

type SceneWindow =
    | WaylandWindow of XdgToplevel
    | BuiltinWindow of AppWindow

module SceneWindow =
    let id = function
        // Uid is process-unique; tl.Id (the Wayland object id) collides across clients.
        | WaylandWindow tl -> tl.Uid
        | BuiltinWindow w -> -(abs (w.Title.GetHashCode()) % 1000000 + 1)
    let title = function
        | WaylandWindow tl -> if tl.Title = "" then tl.AppId else tl.Title
        | BuiltinWindow w -> w.Title
    let isVisible = function
        | WaylandWindow tl -> tl.XdgSurface.Surface.Mapped
        | BuiltinWindow w -> w.Visible

let createWindow title x y width height view =
    createRoot (fun dispose ->
        { Title = title
          X = x; Y = y
          Width = width; Height = height
          Visible = true
          Root = dyn Toolkit.theme view
          Dispose = dispose
          NeedsRedraw = true
          DecorationTheme = None })

let createClockWindow x y = createWindow "Clock" x y 250 150 Clock.view
let createSystemMonitorWindow x y = createWindow "System Monitor" x y 280 200 SystemMonitor.view

// =============================================================================
// Desktop Panel / Taskbar
// =============================================================================

/// XDG desktop-entry (.desktop) applications — Name + cleaned Exec — for the menu.
module DesktopEntries =
    type Entry = { Name: string; Exec: string }

    let private appDirs () =
        let xdg =
            match Environment.GetEnvironmentVariable "XDG_DATA_DIRS" with
            | null | "" -> "/usr/local/share:/usr/share"
            | d -> d
        [ yield! xdg.Split(':') |> Array.toList |> List.map (fun d -> Path.Combine(d, "applications"))
          match Environment.GetEnvironmentVariable "HOME" with
          | null | "" -> ()
          | h -> yield Path.Combine(h, ".local/share/applications") ]

    let private parse (path: string) : Entry option =
        try
            let mutable inEntry = false
            let mutable name = ""
            let mutable exec = ""
            let mutable hide = false
            let mutable typ = "Application"
            for raw in File.ReadAllLines path do
                let l = raw.Trim()
                if l.StartsWith "[" then inEntry <- (l = "[Desktop Entry]")
                elif inEntry then
                    let i = l.IndexOf '='
                    if i > 0 then
                        let k = l.Substring(0, i)
                        let v = l.Substring(i + 1)
                        match k with
                        | "Name" when name = "" -> name <- v
                        | "Exec" when exec = "" -> exec <- v
                        | "Type" -> typ <- v
                        | "NoDisplay" | "Hidden" -> if v.Trim().ToLowerInvariant() = "true" then hide <- true
                        | _ -> ()
            if hide || typ <> "Application" || name = "" || exec = "" then None
            else
                // strip field codes (%u %f %U %F %i %c %k …)
                let cleanExec =
                    exec.Split(' ') |> Array.filter (fun tok -> not (tok.StartsWith "%")) |> String.concat " "
                Some { Name = name; Exec = cleanExec.Trim() }
        with _ -> None

    let mutable private cache: Entry list option = None
    let load () : Entry list =
        match cache with
        | Some e -> e
        | None ->
            let entries =
                appDirs ()
                |> List.collect (fun d ->
                    try if Directory.Exists d then List.ofArray (Directory.GetFiles(d, "*.desktop")) else []
                    with _ -> [])
                |> List.choose parse
                |> List.distinctBy (fun e -> e.Name)
                |> List.sortBy (fun e -> e.Name.ToLowerInvariant())
            cache <- Some entries
            entries

type WindowInfo =
    { Id: int
      Title: string
      AppId: string
      Focused: bool }

module DesktopPanel =
    let private windows = signal ([]: WindowInfo list)
    let private clock = signal DateTime.Now
    let private launcherOpen = signal false
    let private notifOpen = signal false
    let private quickOpen = signal false
    let private launcherSearch = signal ""
    let private menuScroll = signal 0.0

    let mutable internal launcherWindow: AppWindow option = None
    let mutable internal notifWindow: AppWindow option = None
    let mutable internal quickWindow: AppWindow option = None

    let mutable onLaunchApp: string -> unit = ignore
    let mutable onFocusWindow: int -> unit = ignore
    let mutable onLock: unit -> unit = ignore
    let mutable onExit: unit -> unit = ignore
    let mutable onSuspend: unit -> unit = ignore
    let mutable onReboot: unit -> unit = ignore
    let mutable onPowerOff: unit -> unit = ignore
    let mutable onScreenshot: unit -> unit = ignore
    let workspaceCount = 4
    let currentWorkspace = signal 0
    let mutable onSwitchWorkspace: int -> unit = ignore
    let mutable onPopupChanged: unit -> unit = ignore

    let updateWindows (items: WindowInfo list) = windows.Value <- items

    let tickClock () =
        let now = DateTime.Now
        let prev = clock.Peek()
        if now.Ticks / TimeSpan.TicksPerMinute = prev.Ticks / TimeSpan.TicksPerMinute then false
        else
            batch (fun () ->
                clock.Value <- now
                Toasts.tickClock ())
            true

    let private resizePopup height (popup: AppWindow option) =
        match popup with
        | Some w when w.Height <> height ->
            w.Height <- height
            w.NeedsRedraw <- true
            onPopupChanged ()
        | _ -> ()

    let private setQuery query =
        batch (fun () ->
            launcherSearch.Value <- query
            menuScroll.Value <- 0.0)

    let isLauncherOpen () = launcherOpen.Peek()

    let private setLauncher opening =
        batch (fun () ->
            setQuery ""
            launcherOpen.Value <- opening)
        resizePopup (if opening then 440 else 0) launcherWindow

    let toggleLauncher () = setLauncher (not (isLauncherOpen ()))
    let closeLauncher () = setLauncher false

    let private matches =
        memo (fun () ->
            let q = launcherSearch.Value.Trim()
            let entries = DesktopEntries.load ()
            if q = "" then entries
            else entries |> List.filter (fun e -> e.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))

    /// US-QWERTY evdev scancodes for the launcher's type-to-search.
    let private charOf = function
        | 16u -> Some 'q' | 17u -> Some 'w' | 18u -> Some 'e' | 19u -> Some 'r' | 20u -> Some 't'
        | 21u -> Some 'y' | 22u -> Some 'u' | 23u -> Some 'i' | 24u -> Some 'o' | 25u -> Some 'p'
        | 30u -> Some 'a' | 31u -> Some 's' | 32u -> Some 'd' | 33u -> Some 'f' | 34u -> Some 'g'
        | 35u -> Some 'h' | 36u -> Some 'j' | 37u -> Some 'k' | 38u -> Some 'l'
        | 44u -> Some 'z' | 45u -> Some 'x' | 46u -> Some 'c' | 47u -> Some 'v' | 48u -> Some 'b'
        | 49u -> Some 'n' | 50u -> Some 'm' | 57u -> Some ' '
        | 2u -> Some '1' | 3u -> Some '2' | 4u -> Some '3' | 5u -> Some '4' | 6u -> Some '5'
        | 7u -> Some '6' | 8u -> Some '7' | 9u -> Some '8' | 10u -> Some '9' | 11u -> Some '0'
        | _ -> None

    let private launch (entry: DesktopEntries.Entry) =
        closeLauncher ()
        onLaunchApp entry.Exec

    let feedLauncherKey (kc: uint32) =
        match kc with
        | 1u -> closeLauncher ()
        | 14u ->
            let s = launcherSearch.Peek()
            if s.Length > 0 then setQuery (s.Substring(0, s.Length - 1))
        | 28u | 96u -> matches.Peek() |> List.tryHead |> Option.iter launch
        | _ -> charOf kc |> Option.iter (fun c -> setQuery (launcherSearch.Peek() + string c))

    let private setNotif opening =
        notifOpen.Value <- opening
        resizePopup (if opening then 400 else 0) notifWindow

    let toggleNotif () = setNotif (not (notifOpen.Peek()))
    let closeNotif () = setNotif false

    let private setQuick opening =
        if opening then Volume.refresh ()
        quickOpen.Value <- opening
        resizePopup (if opening then 360 else 0) quickWindow

    let toggleQuick () = setQuick (not (quickOpen.Peek()))
    let closeQuick () = setQuick false

    let private workspacePager () =
        Toolkit.hstack 2.0
            [ for i in 0 .. workspaceCount - 1 ->
                Toolkit.taskButtonf (fun () -> string (i + 1)) (fun () -> currentWorkspace.Value = i)
                    (fun () -> onSwitchWorkspace i) ]

    let private taskButtons () =
        switchBy (fun () -> windows.Value) (List.map (fun w -> w.Id)) (fun items ->
            Toolkit.hstack 4.0
                [ for item in items do
                    let state () = windows.Value |> List.tryFind (fun w -> w.Id = item.Id)
                    yield
                        Toolkit.taskButtonf
                            (fun () -> match state () with Some w -> w.Title | None -> item.Title)
                            (fun () -> match state () with Some w -> w.Focused | None -> false)
                            (fun () -> onFocusWindow item.Id) ])

    let private trayView () =
        dyn (fun () -> Tray.items.Value) (fun () ->
            Toolkit.hstack 5.0
                [ for item in Tray.items.Peek() do
                    let content =
                        match item.Icon with
                        | Some fb ->
                            let source = rect 0.0 0.0 (float fb.W) (float fb.H)
                            canvas 18.0 18.0 (fun x y w h -> [ DrawImage(fb, source, rect x y w h, true) ])
                        | None ->
                            let s = if item.Title <> "" then item.Title else item.Id
                            Toolkit.dim (if s.Length > 6 then s.Substring(0, 6) else s)
                    yield clickable (fun () -> Tray.onActivate item.Service) content ])

    let view () =
        let status () =
            let net = SystemState.NetworkState.Value
            let prefix = if net = "" then "" else net + "  "
            let suffix = match SystemState.Battery.Value with Some (p, _) -> sprintf "  %d%%" p | None -> ""
            sprintf "%s♪ %s%s" prefix (Volume.label ()) suffix
        let badge () =
            if Toasts.dnd.Value then "DND"
            else
                Toasts.revision.Value |> ignore
                let n = Toasts.historyCount ()
                if n > 0 then sprintf "• %d" n else "○"
        Toolkit.panelBar 36.0
            [ Toolkit.toolButton (Toolkit.labelBold "Apps") toggleLauncher
              workspacePager ()
              taskButtons () ]
            [ trayView ()
              Toolkit.toolButton (Toolkit.dimf status) toggleQuick
              Toolkit.toolButton (Toolkit.dimf badge) toggleNotif
              Toolkit.toolButton (Toolkit.labelf (fun () -> clock.Value.ToString("HH:mm"))) toggleQuick ]

    let appMenuContent () =
        let t = Toolkit.theme ()
        let action name run = Toolkit.textItem name (fun () -> closeLauncher (); run ())
        let list = forEachCol 1.0 CStretch (fun () -> matches.Value) (fun e -> e.Name)
                       (fun e -> Toolkit.textItem e.Name (fun () -> launch e))
        Toolkit.vstack 2.0
            [ Toolkit.frame false t.DocumentBg
                  (padding 6.0 (Toolkit.fieldf (fun () ->
                      let q = launcherSearch.Value
                      if q = "" then "Type to search…" else q + "|")))
              Toolkit.textf 10.0 t.TextDimColor true (fun () -> sprintf "APPLICATIONS (%d)" matches.Value.Length)
              expanded 1 (Toolkit.scroll menuScroll list)
              Toolkit.separator ()
              Toolkit.sectionLabel "Session"
              action "Lock" (fun () -> onLock ())
              action "Suspend" (fun () -> onSuspend ())
              action "Restart" (fun () -> onReboot ())
              action "Power Off" (fun () -> onPowerOff ())
              action "Log out" (fun () -> onExit ())
              action "Exit Composit" (fun () -> onExit ()) ]

    let launcherView () =
        show (fun () -> launcherOpen.Value) (fun () ->
            Toolkit.frame true (Toolkit.theme ()).PanelBg (padding 6.0 (appMenuContent ())))

    let notifView () =
        show (fun () -> notifOpen.Value) (fun () ->
            Toolkit.frame true (Toolkit.theme ()).PanelBg (padding 6.0 (Toasts.centerView ())))

    let private cycleTheme () =
        let cur = (Toolkit.theme ()).Name
        let themes = Theme.allThemes
        let idx = themes |> List.tryFindIndex (fun t -> t.Name = cur) |> Option.defaultValue -1
        applyTheme themes.[(idx + 1) % themes.Length]

    let private calendarView () =
        switchBy (fun () -> clock.Value.Date) id (fun now ->
            let first = DateTime(now.Year, now.Month, 1)
            let lead = int first.DayOfWeek
            let days = DateTime.DaysInMonth(now.Year, now.Month)
            let cell w = Toolkit.width 30.0 (rowA MCenter CCenter 0.0 [ w ])
            let header = Toolkit.hstack 1.0 [ for d in [ "Su"; "Mo"; "Tu"; "We"; "Th"; "Fr"; "Sa" ] -> cell (Toolkit.caption d) ]
            let cells =
                [ for _ in 1 .. lead -> cell (Element())
                  for d in 1 .. days do
                      let s = string d
                      yield cell (if d = now.Day then Toolkit.labelBold s else Toolkit.label s) ]
            let rows = cells |> List.chunkBySize 7 |> List.map (Toolkit.hstack 1.0)
            Toolkit.vstack 2.0 ([ Toolkit.labelBold (now.ToString("dddd, MMMM d")); header ] @ rows))

    let quickContent () =
        let t = Toolkit.theme ()
        let status () =
            let net = SystemState.NetworkState.Value
            let net = if net = "" || net = "unknown" then "Offline" else net
            let battery = match SystemState.Battery.Value with Some (p, st) -> sprintf "   ·   %d%% %s" p st | None -> ""
            net + battery
        Toolkit.panel
            (Toolkit.vstack 7.0
                [ Toolkit.hstack 8.0 [ Toolkit.label "Status"; Toolkit.dimf status ]
                  calendarView ()
                  Toolkit.separator ()
                  Toolkit.hstack 6.0
                      [ Toolkit.button "–" Volume.down
                        Toolkit.width 120.0
                            (Toolkit.progress 12.0 (fun () -> float Volume.percent.Value / 100.0)
                                (fun () -> if Volume.muted.Value then t.TextDimColor else t.PrimaryColor))
                        Toolkit.button "+" Volume.up
                        Toolkit.buttonf (fun () -> if Volume.muted.Value then "Unmute" else "Mute") Volume.toggleMute ]
                  clickable Toasts.toggleDnd (Toolkit.toggleRowf "Do Not Disturb" (fun () -> Toasts.dnd.Value))
                  Toolkit.hstack 8.0 [ Toolkit.label "Theme"; Toolkit.button t.Name cycleTheme ]
                  Toolkit.hstack 8.0 [ Toolkit.label "Screen"; Toolkit.button "Screenshot" (fun () -> closeQuick (); onScreenshot ()) ]
                  Toolkit.separator ()
                  Toolkit.hstack 6.0
                      [ Toolkit.button "Lock" (fun () -> closeQuick (); onLock ())
                        Toolkit.button "Suspend" (fun () -> closeQuick (); onSuspend ())
                        Toolkit.button "Power Off" (fun () -> closeQuick (); onPowerOff ()) ] ])

    let quickView () = show (fun () -> quickOpen.Value) quickContent

let createDesktopPanel screenWidth = createWindow "Panel" 0 0 screenWidth 36 DesktopPanel.view

let createLauncherPopup () =
    let w = createWindow "Launcher" 0 36 252 0 DesktopPanel.launcherView
    DesktopPanel.launcherWindow <- Some w
    w

let createNotifPopup screenWidth =
    let w = createWindow "Notifications" (max 0 (screenWidth - 360)) 36 360 0 DesktopPanel.notifView
    DesktopPanel.notifWindow <- Some w
    w

let createQuickPopup screenWidth =
    let w = createWindow "Quick Settings" (max 0 (screenWidth - 312)) 36 312 0 DesktopPanel.quickView
    DesktopPanel.quickWindow <- Some w
    w

/// Native settings panes backed by compositor and session status signals.
module SystemSettings =
    let private activeTab = signal 0
    let setTab i = activeTab.Value <- i

    let private friendlyKind = function
        | "802-11-wireless" -> "Wi-Fi"
        | "802-3-ethernet" -> "Ethernet"
        | "" -> "—"
        | other -> other

    let private networkPane () =
        Toolkit.vstack 3.0
            [ Toolkit.infoRowf "Status" (fun () -> SystemState.NetworkState.Value)
              Toolkit.infoRowf "Type" (fun () -> friendlyKind SystemState.PrimaryKind.Value)
              Toolkit.separator ()
              Toolkit.sectionLabel "Active connections"
              switchBy (fun () -> SystemState.Connections.Value) id (function
                  | [] -> Toolkit.dim "  (none)"
                  | connections ->
                      Toolkit.vstack 3.0
                          [ for c in connections -> Toolkit.infoRow c.Name (friendlyKind c.Kind) ]) ]

    let private powerPane () =
        switchBy (fun () -> SystemState.Battery.Value) id (function
            | Some (pct, status) ->
                Toolkit.vstack 3.0
                    [ Toolkit.infoRow "Battery" (sprintf "%d%%" pct)
                      Toolkit.infoRow "Status" status ]
            | None -> Toolkit.infoRow "Power" "AC (no battery)")

    let private soundPane () =
        let t = Toolkit.theme ()
        Toolkit.vstack 6.0
            [ Toolkit.infoRowf "Output" (fun () -> if Volume.muted.Value then "Muted" else Volume.label ())
              Toolkit.progress 12.0 (fun () -> float Volume.percent.Value / 100.0)
                  (fun () -> if Volume.muted.Value then t.TextDimColor else t.PrimaryColor)
              Toolkit.hstack 6.0
                  [ Toolkit.button "–" Volume.down
                    Toolkit.button "+" Volume.up
                    Toolkit.buttonf (fun () -> if Volume.muted.Value then "Unmute" else "Mute") Volume.toggleMute ] ]

    let private appearancePane () =
        let current = (Toolkit.theme ()).Name
        Toolkit.vstack 1.0
            [ yield Toolkit.sectionLabel "Theme"
              for theme in Theme.allThemes do
                  let active = theme.Name = current
                  let name = (if active then "• " else "   ") + theme.Name
                  yield Toolkit.menuItem (fun () -> active) name (fun () -> applyTheme theme) ]

    let private displayPane () =
        Toolkit.vstack 3.0
            [ Toolkit.infoRowf "Resolution" (fun () -> let w, h = SystemState.Resolution.Value in sprintf "%d × %d" w h)
              Toolkit.infoRowf "Mode" (fun () -> SystemState.DisplayMode.Value)
              Toolkit.infoRow "Outputs" "1 (virtual)" ]

    let private systemPane () =
        Toolkit.vstack 3.0
            [ Toolkit.infoRow "Host" SystemState.Hostname
              Toolkit.infoRow "Compositor" "Composit 0.1"
              Toolkit.infoRow "Engine" ".NET 10 · F# · io_uring"
              Toolkit.infoRowf "Display" (fun () ->
                  let w, h = SystemState.Resolution.Value
                  sprintf "%d×%d · %s" w h SystemState.DisplayMode.Value)
              Toolkit.infoRowf "Windows" (fun () -> string SystemState.WindowCount.Value)
              Toolkit.infoRowf "Uptime" (fun () -> SystemMonitor.formatUptime SystemMonitor.stats.Value.Uptime) ]

    let private tab i name onSelect =
        Toolkit.taskButtonf (fun () -> name) (fun () -> activeTab.Value = i)
            (fun () -> setTab i; onSelect ())

    let view () =
        Toolkit.vstack 8.0
            [ Toolkit.hstack 3.0
                  [ tab 0 "Network" ignore
                    tab 1 "Sound" Volume.refresh
                    tab 2 "Theme" ignore
                    tab 3 "Display" ignore
                    tab 4 "Power" ignore
                    tab 5 "System" ignore ]
              Toolkit.separator ()
              switchBy (fun () -> activeTab.Value) id (function
                  | 0 -> networkPane ()
                  | 1 -> soundPane ()
                  | 2 -> appearancePane ()
                  | 3 -> displayPane ()
                  | 4 -> powerPane ()
                  | _ -> systemPane ()) ]

let createSystemSettingsWindow x y =
    createWindow "System Settings" x y 460 300 (fun () -> padding 8.0 (SystemSettings.view ()))

module AboutBox =
    let view () =
        let t = Toolkit.theme ()
        Toolkit.panel
            (Toolkit.vstack 12.0
                [ columnA MStart CCenter 4.0
                      [ Toolkit.textBold 18.0 t.TextColor "Composit"
                        Toolkit.caption "F# Wayland Compositor" ]
                  Toolkit.separator ()
                  Toolkit.group
                      (Toolkit.vstack 6.0
                          [ Toolkit.label "Version 0.1"
                            Toolkit.label "Built with .NET 10 and F#"
                            Toolkit.caption "Renderer: Software rasterizer"
                            Toolkit.caption "Protocols: xdg-shell, layer-shell" ])
                  Toolkit.separator ()
                  columnA MStart CCenter 0.0 [ Toolkit.caption "Copyright 2025 Composit Authors" ] ])

let createAboutWindow x y = createWindow "About Composit" x y 280 240 AboutBox.view

module Preferences =
    let private description = function
        | Theme.Tab -> "Tabbed title bars, 3D bevels"
        | Theme.FullWidth -> "Dark theme, rounded corners"
        | Theme.Amber -> "Polished tab, warm gradients"
        | Theme.Slate -> "Clean Haiku-inspired, accent stripe"
        | Theme.Neon -> "Dramatic warm glow, radial gradient"
        | Theme.Motif -> "MWM/CDE bevels, square frames"
        | Theme.Wm2 -> "Cannam's wm2: vertical tab, monochrome"

    let private metalOption label variant =
        Toolkit.taskButtonf (fun () -> label) (fun () -> Theme.currentMotifMetal () = variant)
            (fun () -> Theme.setMotifMetal variant)

    let private themeOption (current: Theme.Theme) (choice: Theme.Theme) =
        let name = if current.Name = choice.Name then "• " + choice.Name else choice.Name
        Toolkit.selectedButton (fun () -> current.Name = choice.Name)
            (padXY 8.0 5.0
                (Toolkit.hstack 8.0
                    [ columnA MStart CStart 2.0 [ Toolkit.labelBold name; Toolkit.caption (description choice.TabStyle) ]
                      Toolkit.hstack 3.0
                          [ colorSwatch choice.DesktopColor; colorSwatch choice.ActiveTabColor
                            colorSwatch choice.PanelBg; colorSwatch choice.PrimaryColor ] ]))
            (fun () -> applyTheme choice)

    let view () =
        let t = Toolkit.theme ()
        let sample name color = columnA MStart CCenter 2.0 [ colorSwatch color; Toolkit.caption name ]
        Toolkit.panel
            (Toolkit.vstack 8.0
                [ Toolkit.heading "Preferences"
                  Toolkit.separator ()
                  Toolkit.sectionLabel "Theme"
                  Toolkit.vstack 4.0 (List.map (themeOption t) Theme.allThemes)
                  Toolkit.separator ()
                  Toolkit.sectionLabel "Motif metal (GPU shader)"
                  Toolkit.hstack 4.0
                      [ metalOption "Pixel" Theme.Pixel
                        metalOption "Polish" Theme.Polish
                        metalOption "Brushed" Theme.Brushed
                        metalOption "Ridged" Theme.Ridged ]
                  Toolkit.separator ()
                  Toolkit.sectionLabel "Active Colors"
                  Toolkit.hstack 6.0
                      [ sample "Desktop" t.DesktopColor
                        sample "Tab" t.ActiveTabColor
                        sample "Panel" t.PanelBg
                        sample "Primary" t.PrimaryColor
                        sample "Error" t.ErrorColor ] ])

let createPreferencesWindow x y = createWindow "Preferences" x y 340 560 Preferences.view

module BeOSDemo =
    let private clicks = signal 0
    let private progress = signal 0.4
    let private grid = signal true
    let private aa = signal false

    let private check name (state: Signal<bool>) =
        clickable (fun () -> state.Update not) (Toolkit.toggleRowf name (fun () -> state.Value))

    let view () =
        let t = Toolkit.theme ()
        let tab =
            match t.TabStyle with
            | Theme.Tab -> "Tabbed"
            | Theme.FullWidth -> "Full width"
            | Theme.Amber -> "Amber"
            | Theme.Slate -> "Slate"
            | Theme.Neon -> "Neon"
            | Theme.Motif -> "Motif"
            | Theme.Wm2 -> "wm2 (left)"
        let field w s =
            Toolkit.width w (Toolkit.frame false t.DocumentBg (padXY 4.0 3.0 (Toolkit.label s)))
        Toolkit.panel
            (Toolkit.vstack 8.0
                [ Toolkit.heading "Widget Demo"
                  Toolkit.separator ()
                  Toolkit.sectionLabel "Buttons"
                  Toolkit.hstack 6.0
                      [ Toolkit.button "Click Me" (fun () -> clicks.Update ((+) 1))
                        Toolkit.button "Reset" (fun () -> clicks.Value <- 0)
                        Toolkit.frame true t.ControlBg (padXY 12.0 5.0 (Toolkit.dim "Disabled")) ]
                  Toolkit.dimf (fun () -> sprintf "Clicked: %d times" clicks.Value)
                  Toolkit.separator ()
                  Toolkit.sectionLabel "Checkboxes"
                  Toolkit.hstack 16.0 [ check "Show grid" grid; check "Antialiasing" aa ]
                  Toolkit.separator ()
                  Toolkit.sectionLabel "Progress"
                  Toolkit.hstack 0.0 [ Toolkit.width 180.0 (Toolkit.progress 16.0 (fun () -> progress.Value) (fun () -> t.PrimaryColor)) ]
                  Toolkit.hstack 6.0
                      [ Toolkit.button "−" (fun () -> progress.Update (fun v -> max 0.0 (v - 0.1)))
                        Toolkit.labelf (fun () -> sprintf "%.0f%%" (progress.Value * 100.0))
                        Toolkit.button "+" (fun () -> progress.Update (fun v -> min 1.0 (v + 0.1))) ]
                  Toolkit.separator ()
                  Toolkit.sectionLabel "Text Fields"
                  Toolkit.hstack 8.0 [ field 120.0 "Hello, Motif!"; field 80.0 "/boot/home" ]
                  Toolkit.separator ()
                  Toolkit.sectionLabel "Inset Panel"
                  Toolkit.group
                      (Toolkit.vstack 4.0
                          [ Toolkit.infoRow "Theme:" t.Name
                            Toolkit.infoRow "Border:" (sprintf "%dpx bevel" t.BorderWidth)
                            Toolkit.infoRow "Tab:" tab
                            Toolkit.hstack 4.0
                                [ Toolkit.label "Colors:"; colorSwatch t.ActiveTabColor
                                  colorSwatch t.DesktopColor; colorSwatch t.PrimaryColor
                                  colorSwatch t.ErrorColor; colorSwatch t.SuccessColor ] ]) ])

let createBeOSDemoWindow x y = createWindow "Widget Demo" x y 340 500 BeOSDemo.view
