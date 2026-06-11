/// Built-in utility applications
module Composit.Shell.Apps

open System
open System.IO
open Composit.Ui.Reactive
open Composit.Ui.Widget
open Composit.Compositor

module Reactive = Composit.Ui.Reactive
module Menu = Composit.Ui.Menu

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

    /// Mutable callback for launching apps
    let mutable onLaunchApp: (string -> unit) = fun _ -> ()

    /// Mutable callback for window focus
    let mutable onFocusWindow: (int -> unit) = fun _ -> ()

    /// Mutable callback for window close
    let mutable onCloseWindow: (int -> unit) = fun _ -> ()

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
        match launcherWindow with
        | Some lw ->
            lw.Height <- if opening then 110 else 0
            lw.NeedsRedraw <- true
        | None -> ()

    /// Close the launcher popup
    let closeLauncher () =
        panelState.LauncherState.IsOpen.Value <- false
        match launcherWindow with
        | Some lw -> lw.Height <- 0; lw.NeedsRedraw <- true
        | None -> ()

    /// Panel widget builder
    let view () =
        dynamic (fun () ->
            let t = Theme.currentUiTheme()
            panelBar Top 36.0
                [ panelButton (textBoldStyled 13.0 t.TextColor "Apps") "Applications" toggleLauncher ]
                [ dynamic (fun () -> windowList panelState.Windows.Value onFocusWindow onCloseWindow) ]
                [ dynamic (fun () -> statusArea panelState.ClockText.Value) ])

    /// Launcher popup widget builder
    let launcherView () =
        Menu.appLauncher
            panelState.LauncherState
            defaultApps
            (fun app ->
                closeLauncher()
                onLaunchApp app.Command)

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
        Width = 160; Height = 0  // starts hidden (height=0)
        Visible = true
        Builder = fun () -> dynamic DesktopPanel.launcherView
        NeedsRedraw = true
        DecorationTheme = None
    }
    DesktopPanel.launcherWindow <- Some w
    w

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
