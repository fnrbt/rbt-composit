/// Built-in utility applications
module Composit.Shell.Apps

open System
open System.IO
open Composit.Ui.Reactive
open Composit.Ui.Widget
open Composit.Compositor

module Reactive = Composit.Ui.Reactive
module Menu = Composit.Ui.Menu
module Toolkit = Composit.Applets.Toolkit
module SystemState = Composit.Applets.SystemState
module Volume = Composit.Applets.Volume

let private colorSwatch = Composit.Ui.Widgets.colorSwatch

let private beosPanel child =
    let t = Theme.currentUiTheme()
    box t.Shadow (
        Padding({ Left = 1.0; Top = 1.0; Right = 0.0; Bottom = 0.0 },
            box t.Highlight (
                Padding({ Left = 0.0; Top = 0.0; Right = 1.0; Bottom = 1.0 },
                    box t.SurfaceColor (pad 8.0 child)))))

let private beosButton label onClick =
    let hovered = signal false
    dynamic (fun () ->
        let t = Theme.currentUiTheme()
        let bg = if hovered.Value then t.SurfaceLight else t.ControlBg
        hoverable (fun h -> hovered.Value <- h)
            (clickable onClick
                (box t.Highlight (
                    Padding({ Left = 1.0; Top = 1.0; Right = 0.0; Bottom = 0.0 },
                        box t.Shadow (
                            Padding({ Left = 0.0; Top = 0.0; Right = 1.0; Bottom = 1.0 },
                                box bg (
                                    padXY 10.0 5.0 (textBoldStyled 12.0 t.TextColor label)))))))))

// =============================================================================
// Clock App
// =============================================================================

module Clock =
    /// Clock state
    let time = signal (DateTime.Now)

    /// Update the time (call this from main loop)
    let tick () =
        time.Value <- DateTime.Now

    /// Clock widget
    let view () =
        let t = time.Value
        card (
            columnSpaced 8.0 [
                textStyled 12.0 Colors.textDim "CLOCK"
                divider
                center (
                    columnSpaced 4.0 [
                        textBoldStyled 48.0 Colors.text (t.ToString("HH:mm:ss"))
                        center (textStyled 16.0 Colors.textDim (t.ToString("dddd, MMMM d")))
                    ]
                )
            ]
        )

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

    /// System monitor widget
    let view () =
        let s = stats.Value
        let memPercent = if s.MemTotal > 0L then float s.MemUsed / float s.MemTotal else 0.0

        card (
            columnSpaced 12.0 [
                textStyled 12.0 Colors.textDim "SYSTEM MONITOR"
                divider

                // CPU
                columnSpaced 4.0 [
                    rowSpaced 8.0 [
                        textBold "CPU"
                        expanded (empty)
                        textStyled 14.0 (if s.CpuUsage > 0.8 then Colors.error elif s.CpuUsage > 0.5 then Colors.warning else Colors.success)
                            (sprintf "%.0f%%" (s.CpuUsage * 100.0))
                    ]
                    progressBar s.CpuUsage (if s.CpuUsage > 0.8 then Colors.error elif s.CpuUsage > 0.5 then Colors.warning else Colors.success)
                ]

                // Memory
                columnSpaced 4.0 [
                    rowSpaced 8.0 [
                        textBold "Memory"
                        expanded (empty)
                        textStyled 14.0 Colors.text (sprintf "%s / %s" (formatBytes s.MemUsed) (formatBytes s.MemTotal))
                    ]
                    progressBar memPercent Colors.primary
                ]

                // Uptime
                rowSpaced 8.0 [
                    textStyled 12.0 Colors.textDim "Uptime:"
                    textStyled 12.0 Colors.text (formatUptime s.Uptime)
                ]
            ]
        )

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
    Builder: unit -> Widget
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

/// Create a clock window
let createClockWindow x y =
    {
        Title = "Clock"
        X = x; Y = y
        Width = 250; Height = 150
        Visible = true
        Builder = fun () -> dynamic Clock.view
        NeedsRedraw = true
        DecorationTheme = None
    }

/// Create a system monitor window
let createSystemMonitorWindow x y =
    {
        Title = "System Monitor"
        X = x; Y = y
        Width = 280; Height = 200
        Visible = true
        Builder = fun () -> dynamic SystemMonitor.view
        NeedsRedraw = true
        DecorationTheme = None
    }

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

module DesktopPanel =
    open Composit.Ui.Menu

    /// Apps available in the launcher
    let defaultApps = [
        { Name = "Terminal"; Icon = ""; Command = "foot" }
        { Name = "Files"; Icon = ""; Command = "thunar" }
        { Name = "Editor"; Icon = ""; Command = "mousepad" }
        { Name = "Calculator"; Icon = ""; Command = "gnome-calculator" }
    ]

    /// Panel state
    let panelState = createDesktopPanelState()

    /// Reference to the launcher popup window (set after creation)
    let mutable launcherWindow: AppWindow option = None

    /// Reference to the notification-center popup window (set after creation)
    let mutable notifWindow: AppWindow option = None
    let private notifOpen = signal false

    /// Reference to the quick-settings (control center) popup window
    let mutable quickWindow: AppWindow option = None
    let private quickOpen = signal false

    /// Mutable callback for launching apps
    let mutable onLaunchApp: (string -> unit) = fun _ -> ()

    /// Live search query for the app launcher (type-to-filter).
    let launcherSearch = signal ""

    /// Mutable callback for window focus
    let mutable onFocusWindow: (int -> unit) = fun _ -> ()

    /// Mutable callback for window close
    let mutable onCloseWindow: (int -> unit) = fun _ -> ()

    /// Session actions (wired by the entry point / compositor).
    let mutable onLock: (unit -> unit) = fun () -> ()
    let mutable onExit: (unit -> unit) = fun () -> ()
    let mutable onSuspend: (unit -> unit) = fun () -> ()
    let mutable onReboot: (unit -> unit) = fun () -> ()
    let mutable onPowerOff: (unit -> unit) = fun () -> ()
    let mutable onScreenshot: (unit -> unit) = fun () -> ()
    /// Workspace pager state, mirrored from the compositor.
    let workspaceCount = 4
    let currentWorkspace = signal 0
    let mutable onSwitchWorkspace: (int -> unit) = fun _ -> ()

    /// Persistent scroll offset for the app menu.
    let private menuScroll = signal 0.0

    /// Update panel state with current window info
    let updateWindows (windows: Menu.WindowInfo list) =
        panelState.Windows.Value <- windows

    /// Update clock text
    let tickClock () =
        panelState.ClockText.Value <- DateTime.Now.ToString("HH:mm")

    /// Toggle launcher visibility (called from panel button and close actions)
    let toggleLauncher () =
        let opening = not panelState.LauncherState.IsOpen.Value
        panelState.LauncherState.IsOpen.Value <- opening
        if opening then launcherSearch.Value <- ""
        match launcherWindow with
        | Some lw ->
            lw.Height <- if opening then 440 else 0
            lw.NeedsRedraw <- true
        | None -> ()

    /// Close the launcher popup
    let closeLauncher () =
        panelState.LauncherState.IsOpen.Value <- false
        launcherSearch.Value <- ""
        match launcherWindow with
        | Some lw -> lw.Height <- 0; lw.NeedsRedraw <- true
        | None -> ()

    let isLauncherOpen () = panelState.LauncherState.IsOpen.Value

    /// .desktop entries matching the current search (case-insensitive substring).
    let filteredEntries () : DesktopEntries.Entry list =
        let q = launcherSearch.Value.Trim().ToLowerInvariant()
        DesktopEntries.load ()
        |> List.filter (fun e -> q = "" || e.Name.ToLowerInvariant().Contains q)

    /// US-QWERTY evdev scancode → character, for type-to-search.
    let private charOf (kc: uint32) : char option =
        match kc with
        | 16u -> Some 'q' | 17u -> Some 'w' | 18u -> Some 'e' | 19u -> Some 'r' | 20u -> Some 't'
        | 21u -> Some 'y' | 22u -> Some 'u' | 23u -> Some 'i' | 24u -> Some 'o' | 25u -> Some 'p'
        | 30u -> Some 'a' | 31u -> Some 's' | 32u -> Some 'd' | 33u -> Some 'f' | 34u -> Some 'g'
        | 35u -> Some 'h' | 36u -> Some 'j' | 37u -> Some 'k' | 38u -> Some 'l'
        | 44u -> Some 'z' | 45u -> Some 'x' | 46u -> Some 'c' | 47u -> Some 'v' | 48u -> Some 'b'
        | 49u -> Some 'n' | 50u -> Some 'm' | 57u -> Some ' '
        | 2u -> Some '1' | 3u -> Some '2' | 4u -> Some '3' | 5u -> Some '4' | 6u -> Some '5'
        | 7u -> Some '6' | 8u -> Some '7' | 9u -> Some '8' | 10u -> Some '9' | 11u -> Some '0'
        | _ -> None

    /// Feed a key to the open launcher's search box (press events). Enter launches
    /// the top match, Esc closes, Backspace edits. Caller gates on isLauncherOpen.
    let feedLauncherKey (kc: uint32) : unit =
        match kc with
        | 1u -> closeLauncher ()
        | 14u ->
            let s = launcherSearch.Value
            if s.Length > 0 then launcherSearch.Value <- s.Substring(0, s.Length - 1)
        | 28u | 96u ->
            match filteredEntries () |> List.tryHead with
            | Some e -> closeLauncher (); onLaunchApp e.Exec
            | None -> ()
        | _ ->
            match charOf kc with
            | Some c -> launcherSearch.Value <- launcherSearch.Value + string c
            | None -> ()
        // The popup only redraws when marked dirty (not in the per-frame list).
        match launcherWindow with Some lw -> lw.NeedsRedraw <- true | None -> ()

    /// Toggle / close the notification center popup.
    let toggleNotif () =
        let opening = not notifOpen.Value
        notifOpen.Value <- opening
        match notifWindow with
        | Some nw -> nw.Height <- (if opening then 400 else 0); nw.NeedsRedraw <- true
        | None -> ()

    let closeNotif () =
        notifOpen.Value <- false
        match notifWindow with
        | Some nw -> nw.Height <- 0; nw.NeedsRedraw <- true
        | None -> ()

    /// Toggle / close the quick-settings (control center) popup.
    let toggleQuick () =
        let opening = not quickOpen.Value
        quickOpen.Value <- opening
        if opening then Volume.refresh ()  // pick up current volume on open
        match quickWindow with
        | Some qw -> qw.Height <- (if opening then 360 else 0); qw.NeedsRedraw <- true
        | None -> ()

    let closeQuick () =
        quickOpen.Value <- false
        match quickWindow with
        | Some qw -> qw.Height <- 0; qw.NeedsRedraw <- true
        | None -> ()

    /// Panel widget builder — themed via the native applet toolkit so it matches
    /// the window decorations (wm2/Motif/BeOS) instead of the web-flavored bar.
    /// Workspace pager: one button per virtual desktop, current one highlighted.
    let private workspacePager () : Widget =
        dynamic (fun () ->
            let cur = currentWorkspace.Value
            rowSpaced 2.0
                [ for i in 0 .. workspaceCount - 1 ->
                    Toolkit.taskButton (sprintf "ws%d" i) (string (i + 1)) (i = cur)
                        (fun () -> onSwitchWorkspace i) ])

    /// System tray (StatusNotifierItems): an icon (or short text) per item,
    /// click → Activate. Fed by the session's StatusNotifierWatcher/Host.
    let private trayView () : Widget =
        dynamic (fun () ->
            Composit.Applets.Tray.revision.Value |> ignore
            rowSpaced 5.0
                [ for it in Composit.Applets.Tray.Items ->
                    let content =
                        match it.Icon with
                        | Some fb -> sizedW 18.0 (sizedH 18.0 (image fb))
                        | None ->
                            let s = if it.Title <> "" then it.Title else it.Id
                            Toolkit.dim (if s.Length > 6 then s.Substring(0, 6) else s)
                    clickable (fun () -> Composit.Applets.Tray.onActivate it.Service) content ])

    let view () =
        dynamic (fun () ->
            Toolkit.panelBar 36.0
                [ Toolkit.toolButton "apps" (Toolkit.labelBold "Apps") toggleLauncher
                  workspacePager ()
                  dynamic (fun () ->
                      rowSpaced 4.0
                          [ for w in panelState.Windows.Value ->
                              Toolkit.taskButton (string w.Id) w.Title w.Focused
                                  (fun () -> onFocusWindow w.Id) ]) ]
                [ trayView ()
                  Toolkit.toolButton "quick"
                      (dynamic (fun () ->
                          Volume.revision.Value |> ignore
                          let net = if SystemState.NetworkState = "" then "" else SystemState.NetworkState + "  "
                          let bat = match SystemState.Battery with Some(p,_) -> sprintf "  %d%%" p | None -> ""
                          Toolkit.dim (sprintf "%s♪ %s%s" net (Volume.label ()) bat)))
                      toggleQuick
                  Toolkit.toolButton "notif"
                      (dynamic (fun () ->
                          Composit.Applets.Toasts.revision.Value |> ignore
                          let n = Composit.Applets.Toasts.historyCount ()
                          if Composit.Applets.Toasts.dnd.Value then Toolkit.dim "DND"
                          elif n > 0 then Toolkit.labelBold (sprintf "• %d" n)
                          else Toolkit.dim "○"))
                      toggleNotif
                  Toolkit.toolButton "clock" (Toolkit.label panelState.ClockText.Value) toggleQuick ])

    /// The start-menu content: scrollable .desktop app list + a session section,
    /// themed natively. Shared by the popup and the snapshot harness.
    let appMenuContent () : Widget =
        dynamic (fun () ->
            let q = launcherSearch.Value
            let entries = filteredEntries ()
            Toolkit.vstack 2.0
                [ Toolkit.frame true (Toolkit.theme ()).PanelBg
                      (pad 6.0 (if q = "" then Toolkit.dim "Type to search…" else Toolkit.label (q + "|")))
                  Toolkit.sectionLabel (sprintf "Applications (%d)" entries.Length)
                  sizedH 300.0
                      (scrollWith false true (signal 0.0) menuScroll
                          (Toolkit.vstack 1.0
                              [ for e in entries ->
                                  Toolkit.textItem e.Name (fun () -> closeLauncher (); onLaunchApp e.Exec) ]))
                  Toolkit.separator
                  Toolkit.sectionLabel "Session"
                  Toolkit.textItem "Lock"           (fun () -> closeLauncher (); onLock ())
                  Toolkit.textItem "Suspend"        (fun () -> closeLauncher (); onSuspend ())
                  Toolkit.textItem "Restart"        (fun () -> closeLauncher (); onReboot ())
                  Toolkit.textItem "Power Off"      (fun () -> closeLauncher (); onPowerOff ())
                  Toolkit.textItem "Log out"        (fun () -> closeLauncher (); onExit ())
                  Toolkit.textItem "Exit Composit"  (fun () -> closeLauncher (); onExit ()) ])

    /// Launcher popup widget builder
    let launcherView () =
        dynamic (fun () ->
            if panelState.LauncherState.IsOpen.Value then
                Toolkit.frame true (Toolkit.theme ()).PanelBg (pad 6.0 (sizedW 240.0 (appMenuContent ())))
            else empty)

    /// Notification-center popup widget builder
    let notifView () =
        dynamic (fun () ->
            if notifOpen.Value then
                Toolkit.frame true (Toolkit.theme ()).PanelBg
                    (pad 6.0 (sizedW 340.0 (Composit.Applets.Toasts.centerView ())))
            else empty)

    let private cycleTheme () =
        let cur = (Toolkit.theme ()).Name
        let themes = Composit.Shell.Theme.allThemes
        let idx = themes |> List.tryFindIndex (fun t -> t.Name = cur) |> Option.defaultValue -1
        Composit.Shell.Theme.setTheme themes.[(idx + 1) % themes.Length]

    /// A month calendar with today highlighted.
    let private calendarWidget () : Widget =
        let now = DateTime.Now
        let first = DateTime(now.Year, now.Month, 1)
        let lead = int first.DayOfWeek                 // 0=Sun … 6=Sat
        let days = DateTime.DaysInMonth(now.Year, now.Month)
        let cell (w: Widget) = sizedW 30.0 (center w)
        let header = rowSpaced 1.0 [ for d in [ "Su"; "Mo"; "Tu"; "We"; "Th"; "Fr"; "Sa" ] -> cell (Toolkit.caption d) ]
        let cells =
            [ for _ in 1 .. lead -> cell empty ]
            @ [ for d in 1 .. days ->
                  let s = string d
                  cell (if d = now.Day then Toolkit.labelBold s else Toolkit.label s) ]
        let rows = cells |> List.chunkBySize 7 |> List.map (rowSpaced 1.0)
        Toolkit.vstack 2.0 ([ Toolkit.labelBold (now.ToString("dddd, MMMM d")); header ] @ rows)

    /// Quick-settings (control center) content — calendar, volume, DND, theme, power.
    /// Public so the snapshot harness can render it without the popup gate.
    let quickContent () : Widget =
        dynamic (fun () ->
            Volume.revision.Value |> ignore
            let t = Toolkit.theme ()
            Toolkit.frame true t.PanelBg
                (pad 10.0 (sizedW 290.0
                    (Toolkit.vstack 7.0
                        [ (let net = if SystemState.NetworkState = "" || SystemState.NetworkState = "unknown" then "Offline" else SystemState.NetworkState
                           let bat = match SystemState.Battery with Some (p, st) -> sprintf "   ·   %d%% %s" p st | None -> ""
                           rowSpaced 8.0 [ Toolkit.label "Status"; Toolkit.dim (sprintf "%s%s" net bat) ])
                          calendarWidget ()
                          Toolkit.separator
                          rowSpaced 6.0
                              [ Toolkit.button "–" Volume.down
                                sizedW 120.0 (progressBar (float Volume.Percent / 100.0) (if Volume.Muted then t.TextDimColor else t.PrimaryColor))
                                Toolkit.button "+" Volume.up
                                Toolkit.button (if Volume.Muted then "Unmute" else "Mute") Volume.toggleMute ]
                          clickable (fun () -> Composit.Applets.Toasts.toggleDnd ())
                              (Toolkit.toggleRow "Do Not Disturb" Composit.Applets.Toasts.dnd.Value)
                          rowSpaced 8.0 [ Toolkit.label "Theme"; Toolkit.button t.Name cycleTheme ]
                          rowSpaced 8.0 [ Toolkit.label "Screen"; Toolkit.button "Screenshot" (fun () -> closeQuick (); onScreenshot ()) ]
                          Toolkit.separator
                          rowSpaced 6.0
                              [ Toolkit.button "Lock" (fun () -> closeQuick (); onLock ())
                                Toolkit.button "Suspend" (fun () -> closeQuick (); onSuspend ())
                                Toolkit.button "Power Off" (fun () -> closeQuick (); onPowerOff ()) ] ]))))

    /// Quick-settings popup builder (gated by quickOpen).
    let quickView () =
        dynamic (fun () -> if quickOpen.Value then quickContent () else empty)

/// Create a desktop panel window (full width, at top of screen)
let createDesktopPanel screenWidth =
    {
        Title = "Panel"
        X = 0; Y = 0
        Width = screenWidth; Height = 36
        Visible = true
        Builder = fun () -> dynamic DesktopPanel.view
        NeedsRedraw = true
        DecorationTheme = None
    }

/// Create the launcher popup window (positioned below panel, left-aligned)
let createLauncherPopup () =
    let w = {
        Title = "Launcher"
        X = 0; Y = 36
        Width = 252; Height = 0  // starts hidden (height=0)
        Visible = true
        Builder = fun () -> dynamic DesktopPanel.launcherView
        NeedsRedraw = true
        DecorationTheme = None
    }
    DesktopPanel.launcherWindow <- Some w
    w

/// Create the notification-center popup (positioned below panel, right-aligned)
let createNotifPopup screenWidth =
    let w = {
        Title = "Notifications"
        X = max 0 (screenWidth - 360); Y = 36
        Width = 360; Height = 0  // starts hidden (height=0)
        Visible = true
        Builder = fun () -> dynamic DesktopPanel.notifView
        NeedsRedraw = true
        DecorationTheme = None
    }
    DesktopPanel.notifWindow <- Some w
    w

/// Create the quick-settings (control center) popup, right-aligned below the panel.
let createQuickPopup screenWidth =
    let w = {
        Title = "Quick Settings"
        X = max 0 (screenWidth - 312); Y = 36
        Width = 312; Height = 0  // starts hidden
        Visible = true
        Builder = fun () -> dynamic DesktopPanel.quickView
        NeedsRedraw = true
        DecorationTheme = None
    }
    DesktopPanel.quickWindow <- Some w
    w

/// System Settings — a native scenegraph applet (Network / Power / System tabs),
/// themed via the toolkit. Data comes from Composit.Applets.SystemState, which
/// the Session layer fills from NetworkManager / UPower over D-Bus.
module SystemSettings =
    let private activeTab = signal 0
    /// Select a tab by index (used by the snapshot harness).
    let setTab (i: int) = activeTab.Value <- i

    let private friendlyKind (k: string) =
        match k with
        | "802-11-wireless" -> "Wi-Fi"
        | "802-3-ethernet" -> "Ethernet"
        | "" -> "—"
        | other -> other

    let private networkPane () : Widget =
        Toolkit.vstack 3.0
            [ yield Toolkit.infoRow "Status" SystemState.NetworkState
              yield Toolkit.infoRow "Type" (friendlyKind SystemState.PrimaryKind)
              yield Toolkit.separator
              yield Toolkit.sectionLabel "Active connections"
              if List.isEmpty SystemState.Connections then yield Toolkit.dim "  (none)"
              else for c in SystemState.Connections do yield Toolkit.infoRow c.Name (friendlyKind c.Kind) ]

    let private powerPane () : Widget =
        Toolkit.vstack 3.0
            [ match SystemState.Battery with
              | Some (pct, st) ->
                  yield Toolkit.infoRow "Battery" (sprintf "%d%%" pct)
                  yield Toolkit.infoRow "Status" st
              | None -> yield Toolkit.infoRow "Power" "AC (no battery)" ]

    let private soundPane () : Widget =
        dynamic (fun () ->
            Volume.revision.Value |> ignore  // re-render on volume change
            let t = Toolkit.theme ()
            Toolkit.vstack 6.0
                [ Toolkit.infoRow "Output" (if Volume.Muted then "Muted" else sprintf "%d%%" Volume.Percent)
                  progressBar (float Volume.Percent / 100.0) (if Volume.Muted then t.TextDimColor else t.PrimaryColor)
                  rowSpaced 6.0
                      [ Toolkit.button "–" Volume.down
                        Toolkit.button "+" Volume.up
                        Toolkit.button (if Volume.Muted then "Unmute" else "Mute") Volume.toggleMute ] ])

    let private appearancePane () : Widget =
        dynamic (fun () ->
            let cur = (Toolkit.theme ()).Name
            Toolkit.vstack 1.0
                [ yield Toolkit.sectionLabel "Theme"
                  for th in Composit.Shell.Theme.allThemes ->
                      let active = th.Name = cur
                      Toolkit.menuItem ("apth:" + th.Name)
                          (if active then Toolkit.labelBold ("• " + th.Name) else Toolkit.label ("   " + th.Name))
                          (fun () -> Composit.Shell.Theme.setTheme th) ])

    let private displayPane () : Widget =
        let (w, h) = SystemState.Resolution
        Toolkit.vstack 3.0
            [ Toolkit.infoRow "Resolution" (sprintf "%d × %d" w h)
              Toolkit.infoRow "Mode" SystemState.DisplayMode
              Toolkit.infoRow "Outputs" "1 (virtual)" ]

    let private systemPane () : Widget =
        dynamic (fun () ->
            let (rw, rh) = SystemState.Resolution
            Toolkit.vstack 3.0
                [ Toolkit.infoRow "Host" SystemState.Hostname
                  Toolkit.infoRow "Compositor" "Composit 0.1"
                  Toolkit.infoRow "Engine" ".NET 10 · F# · io_uring"
                  Toolkit.infoRow "Display" (sprintf "%d×%d · %s" rw rh SystemState.DisplayMode)
                  Toolkit.infoRow "Windows" (string SystemState.WindowCount)
                  Toolkit.infoRow "Uptime" (SystemMonitor.formatUptime SystemMonitor.stats.Value.Uptime) ])

    let private tab (i: int) (name: string) (onSelect: unit -> unit) : Widget =
        Toolkit.taskButton ("settab" + name) name (activeTab.Value = i)
            (fun () -> activeTab.Value <- i; onSelect ())

    let view () : Widget =
        dynamic (fun () ->
            Toolkit.vstack 8.0
                [ rowSpaced 3.0
                      [ tab 0 "Network" ignore
                        tab 1 "Sound" Volume.refresh
                        tab 2 "Theme" ignore
                        tab 3 "Display" ignore
                        tab 4 "Power" ignore
                        tab 5 "System" ignore ]
                  Toolkit.separator
                  (match activeTab.Value with
                   | 0 -> networkPane ()
                   | 1 -> soundPane ()
                   | 2 -> appearancePane ()
                   | 3 -> displayPane ()
                   | 4 -> powerPane ()
                   | _ -> systemPane ()) ])

let createSystemSettingsWindow x y =
    { Title = "System Settings"
      X = x; Y = y
      Width = 460; Height = 300
      Visible = true
      Builder = fun () -> dynamic SystemSettings.view
      NeedsRedraw = true
      DecorationTheme = None }

// =============================================================================
// About Box
// =============================================================================

module AboutBox =
    let view () =
        let t = Theme.currentUiTheme()
        box t.PanelBg (
            pad 16.0 (
                columnSpaced 12.0 [
                    center (textBoldStyled 18.0 t.TextColor "Composit")
                    center (textStyled 12.0 t.TextDimColor "F# Wayland Compositor")
                    divider
                    beosPanel (
                        columnSpaced 6.0 [
                            textStyled 12.0 t.TextColor "Version 0.1"
                            textStyled 12.0 t.TextColor "Built with .NET 10 and F#"
                            textStyled 12.0 t.TextDimColor "Renderer: Software rasterizer"
                            textStyled 12.0 t.TextDimColor "Protocols: xdg-shell, layer-shell"
                        ]
                    )
                    divider
                    center (textStyled 11.0 t.TextDimColor "Copyright 2025 Composit Authors")
                ]
            )
        )

let createAboutWindow x y =
    {
        Title = "About Composit"
        X = x; Y = y
        Width = 280; Height = 240
        Visible = true
        Builder = fun () -> dynamic AboutBox.view
        NeedsRedraw = true
        DecorationTheme = None
    }

// =============================================================================
// Preferences Panel
// =============================================================================

module Preferences =
    open Renderer

    let private selectedTheme = Reactive.signal ((Theme.currentUiTheme()).Name)

    let private switchTheme (name: string) =
        let newTheme =
            match name with
            | "Modern" -> Theme.modernTheme
            | "Amber" -> Theme.amberTheme
            | "Slate" -> Theme.slateTheme
            | "Neon" -> Theme.neonTheme
            | "Motif" -> Theme.motifTheme
            | "wm2" -> Theme.wm2Theme
            | _ -> Theme.beosTheme
        Theme.setTheme newTheme
        Composit.WindowDecorations.syncFromTheme()
        selectedTheme.Value <- newTheme.Name

    let private themeDescription (name: string) =
        match name with
        | "BeOS" -> "Tabbed title bars, 3D bevels"
        | "Modern" -> "Dark theme, rounded corners"
        | "Amber" -> "Polished tab, warm gradients"
        | "Slate" -> "Clean Haiku-inspired, accent stripe"
        | "Neon" -> "Dramatic warm glow, radial gradient"
        | "Motif" -> "MWM/CDE bevels, square frames"
        | "wm2" -> "Cannam's wm2: vertical tab, monochrome"
        | _ -> ""

    let private selectedMetal = Reactive.signal (Theme.currentMotifMetal())

    let private metalLabel = function
        | Theme.Pixel -> "Pixel"
        | Theme.Polish -> "Polish"
        | Theme.Brushed -> "Brushed"
        | Theme.Ridged -> "Ridged"

    let private metalDescription = function
        | Theme.Pixel -> "Original FVWM pixel art"
        | Theme.Polish -> "subtle per-element dark vignette"
        | Theme.Brushed -> "cosine-modulated brushed stripes"
        | Theme.Ridged -> "periodic dark notch lines"

    let private switchMetal (v: Theme.MotifMetalVariant) =
        Theme.setMotifMetal v
        selectedMetal.Value <- v

    let private metalOption (v: Theme.MotifMetalVariant) =
        let hovered = Reactive.signal false
        dynamic (fun () ->
            let isSelected = selectedMetal.Value = v
            let t = Theme.currentUiTheme()
            let bg =
                if isSelected then t.PrimaryColor
                elif hovered.Value then t.SurfaceLight
                else t.ControlBg
            let fg = if isSelected then Color.white else t.TextColor
            hoverable (fun h -> hovered.Value <- h)
                (clickable (fun () -> switchMetal v)
                    (box bg
                        (padXY 8.0 4.0
                            (textBoldStyled 11.0 fg (metalLabel v))))))

    let private themeOption (name: string) (theme: Theme.Theme) =
        let hovered = Reactive.signal false
        dynamic (fun () ->
            let isSelected = selectedTheme.Value = name
            let t = Theme.currentUiTheme()
            let bg =
                if isSelected then t.PrimaryColor
                elif hovered.Value then t.SurfaceLight
                else t.ControlBg
            let fg = if isSelected then Color.white else t.TextColor
            hoverable (fun h -> hovered.Value <- h)
                (clickable (fun () -> switchTheme name)
                    (box bg
                        (padXY 12.0 8.0
                            (rowSpaced 12.0 [
                                // Theme name
                                columnSpaced 2.0 [
                                    textBoldStyled 14.0 fg name
                                    textStyled 11.0 (if isSelected then Color.rgb 200uy 200uy 200uy else t.TextDimColor)
                                        (themeDescription name)
                                ]
                                // Color swatches
                                rowSpaced 3.0 [
                                    colorSwatch theme.DesktopColor
                                    colorSwatch theme.ActiveTabColor
                                    colorSwatch theme.PanelBg
                                    colorSwatch theme.PrimaryColor
                                ]
                            ])))))

    let view () =
        let t = Theme.currentUiTheme()
        box t.PanelBg (
            pad 12.0 (
                columnSpaced 10.0 [
                    textBoldStyled 14.0 t.TextColor "Preferences"
                    divider
                    textStyled 12.0 t.TextDimColor "Theme"
                    columnSpaced 4.0 [
                        themeOption "BeOS" Theme.beosTheme
                        themeOption "Modern" Theme.modernTheme
                        themeOption "Amber" Theme.amberTheme
                        themeOption "Slate" Theme.slateTheme
                        themeOption "Neon" Theme.neonTheme
                        themeOption "Motif" Theme.motifTheme
                        themeOption "wm2" Theme.wm2Theme
                    ]
                    divider
                    textStyled 12.0 t.TextDimColor "Motif metal (GPU shader)"
                    rowSpaced 4.0 [
                        metalOption Theme.Pixel
                        metalOption Theme.Polish
                        metalOption Theme.Brushed
                        metalOption Theme.Ridged
                    ]
                    divider
                    textStyled 12.0 t.TextDimColor "Active Colors"
                    rowSpaced 6.0 [
                        columnSpaced 2.0 [
                            colorSwatch t.DesktopColor
                            textStyled 9.0 t.TextDimColor "Desktop"
                        ]
                        columnSpaced 2.0 [
                            colorSwatch t.ActiveTabColor
                            textStyled 9.0 t.TextDimColor "Tab"
                        ]
                        columnSpaced 2.0 [
                            colorSwatch t.PanelBg
                            textStyled 9.0 t.TextDimColor "Panel"
                        ]
                        columnSpaced 2.0 [
                            colorSwatch t.PrimaryColor
                            textStyled 9.0 t.TextDimColor "Primary"
                        ]
                        columnSpaced 2.0 [
                            colorSwatch t.ErrorColor
                            textStyled 9.0 t.TextDimColor "Error"
                        ]
                    ]
                ]
            )
        )

let createPreferencesWindow x y =
    // (Height bumped to fit the Motif metal shader picker row added below the Theme list.)
    {
        Title = "Preferences"
        X = x; Y = y
        Width = 340; Height = 560
        Visible = true
        Builder = fun () -> dynamic Preferences.view
        NeedsRedraw = true
        DecorationTheme = None
    }

// =============================================================================
// BeOS Widget Demo
// =============================================================================

module BeOSDemo =
    open Renderer

    let private clickCount = Reactive.signal 0
    let private sliderVal = Reactive.signal 0.4
    let private checkA = Reactive.signal true
    let private checkB = Reactive.signal false

    /// BeOS-style checkbox
    let private beosCheck (label: string) (state: Reactive.Signal<bool>) =
        let hovered = Reactive.signal false
        dynamic (fun () ->
            let t = Theme.currentUiTheme()
            let isChecked = state.Value
            hoverable (fun h -> hovered.Value <- h)
                (clickable (fun () -> state.Value <- not state.Value)
                    (rowSpaced 6.0 [
                        // Checkbox square (inset bevel)
                        box (if hovered.Value then t.MidHighlight else t.Shadow) (
                            Padding({ Left = 1.0; Top = 1.0; Right = 0.0; Bottom = 0.0 },
                                box t.Highlight (
                                    Padding({ Left = 0.0; Top = 0.0; Right = 1.0; Bottom = 1.0 },
                                        sized 12.0 12.0 (
                                            box t.DocumentBg (
                                                if isChecked then
                                                    center (textStyled 10.0 t.TextColor "X")
                                                else empty
                                            ))))))
                        textStyled 12.0 t.TextColor label
                    ])))

    /// BeOS-style progress bar with bevel inset
    let private beosProgressBar (progress: float) =
        let t = Theme.currentUiTheme()
        let w = 180.0
        let h = 16.0
        sizedW w (
            // Inset frame
            box t.Shadow (
                Padding({ Left = 1.0; Top = 1.0; Right = 0.0; Bottom = 0.0 },
                    box t.Highlight (
                        Padding({ Left = 0.0; Top = 0.0; Right = 1.0; Bottom = 1.0 },
                            sizedH h (
                                box t.DocumentBg (
                                    SizedBox(Some (w * (min 1.0 (max 0.0 progress))), Some h,
                                        box (Color.rgb 102uy 152uy 203uy) empty)
                                )))))))

    /// BeOS-style text input (non-functional display)
    let private beosTextInput (text: string) =
        let t = Theme.currentUiTheme()
        box t.Shadow (
            Padding({ Left = 1.0; Top = 1.0; Right = 0.0; Bottom = 0.0 },
                box t.Highlight (
                    Padding({ Left = 0.0; Top = 0.0; Right = 1.0; Bottom = 1.0 },
                        box t.DocumentBg (
                            padXY 4.0 3.0 (
                                textStyled 12.0 t.TextColor text))))))

    let view () =
        let t = Theme.currentUiTheme()
        let clicks = clickCount.Value
        box t.PanelBg (
            pad 10.0 (
                columnSpaced 8.0 [
                    textBoldStyled 13.0 t.TextColor "Widget Demo"
                    sizedH 1.0 (box t.Shadow empty)

                    // Raised buttons
                    textStyled 11.0 t.TextDimColor "Buttons"
                    rowSpaced 6.0 [
                        beosButton "Click Me" (fun () -> clickCount.Value <- clicks + 1)
                        beosButton "Reset" (fun () -> clickCount.Value <- 0)
                        beosButton "Disabled" (fun () -> ())
                    ]
                    textStyled 11.0 t.TextDimColor (sprintf "Clicked: %d times" clicks)

                    sizedH 1.0 (box t.Shadow empty)

                    // Checkboxes
                    textStyled 11.0 t.TextDimColor "Checkboxes"
                    rowSpaced 16.0 [
                        beosCheck "Show grid" checkA
                        beosCheck "Antialiasing" checkB
                    ]

                    sizedH 1.0 (box t.Shadow empty)

                    // Progress bar
                    textStyled 11.0 t.TextDimColor "Progress"
                    beosProgressBar sliderVal.Value
                    rowSpaced 6.0 [
                        beosButton "-" (fun () -> sliderVal.Value <- max 0.0 (sliderVal.Value - 0.1))
                        textStyled 11.0 t.TextColor (sprintf "%.0f%%" (sliderVal.Value * 100.0))
                        beosButton "+" (fun () -> sliderVal.Value <- min 1.0 (sliderVal.Value + 0.1))
                    ]

                    sizedH 1.0 (box t.Shadow empty)

                    // Text inputs
                    textStyled 11.0 t.TextDimColor "Text Fields"
                    rowSpaced 8.0 [
                        sizedW 120.0 (beosTextInput "Hello, Motif!")
                        sizedW 80.0 (beosTextInput "/boot/home")
                    ]

                    sizedH 1.0 (box t.Shadow empty)

                    // Inset panel with info
                    textStyled 11.0 t.TextDimColor "Inset Panel"
                    beosPanel (
                        columnSpaced 4.0 [
                            rowSpaced 8.0 [
                                textStyled 11.0 t.TextColor "Theme:"
                                textBoldStyled 11.0 t.PrimaryColor t.Name
                            ]
                            rowSpaced 8.0 [
                                textStyled 11.0 t.TextColor "Border:"
                                textStyled 11.0 t.TextColor (sprintf "%dpx bevel" t.BorderWidth)
                            ]
                            rowSpaced 8.0 [
                                textStyled 11.0 t.TextColor "Tab:"
                                textStyled 11.0 t.TextColor (match t.TabStyle with Theme.Tab -> "Tabbed" | Theme.FullWidth -> "Full width" | Theme.Amber -> "Amber" | Theme.Slate -> "Slate" | Theme.Neon -> "Neon" | Theme.Motif -> "Motif" | Theme.Wm2 -> "wm2 (left)")
                            ]
                            rowSpaced 4.0 [
                                textStyled 11.0 t.TextColor "Colors:"
                                colorSwatch t.ActiveTabColor
                                colorSwatch t.DesktopColor
                                colorSwatch t.PrimaryColor
                                colorSwatch t.ErrorColor
                                colorSwatch t.SuccessColor
                            ]
                        ]
                    )
                ]
            )
        )

let createBeOSDemoWindow x y =
    {
        Title = "Widget Demo"
        X = x; Y = y
        Width = 340; Height = 500
        Visible = true
        Builder = fun () -> dynamic BeOSDemo.view
        NeedsRedraw = true
        DecorationTheme = None
    }
