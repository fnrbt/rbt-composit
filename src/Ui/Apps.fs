/// Built-in utility applications
module Composit.Ui.Apps

open System
open System.IO
open Composit.Ui.Reactive
open Composit.Ui.Widget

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
            columnSpaced 8.0f [
                textStyled 12.0f Colors.textDim "CLOCK"
                divider
                center (
                    columnSpaced 4.0f [
                        textBoldStyled 48.0f Colors.text (t.ToString("HH:mm:ss"))
                        center (textStyled 16.0f Colors.textDim (t.ToString("dddd, MMMM d")))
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
        CpuUsage: float32
        MemUsed: int64
        MemTotal: int64
        Uptime: TimeSpan
    }

    let stats = signal {
        CpuUsage = 0.0f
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
                    float32 (totalDiff - idleDiff) / float32 totalDiff
                else 0.0f
            else 0.0f
        with _ -> 0.0f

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
        let memPercent = if s.MemTotal > 0L then float32 s.MemUsed / float32 s.MemTotal else 0.0f

        card (
            columnSpaced 12.0f [
                textStyled 12.0f Colors.textDim "SYSTEM MONITOR"
                divider

                // CPU
                columnSpaced 4.0f [
                    rowSpaced 8.0f [
                        textBold "CPU"
                        expanded (empty)
                        textStyled 14.0f (if s.CpuUsage > 0.8f then Colors.error elif s.CpuUsage > 0.5f then Colors.warning else Colors.success)
                            (sprintf "%.0f%%" (s.CpuUsage * 100.0f))
                    ]
                    progressBar s.CpuUsage (if s.CpuUsage > 0.8f then Colors.error elif s.CpuUsage > 0.5f then Colors.warning else Colors.success)
                ]

                // Memory
                columnSpaced 4.0f [
                    rowSpaced 8.0f [
                        textBold "Memory"
                        expanded (empty)
                        textStyled 14.0f Colors.text (sprintf "%s / %s" (formatBytes s.MemUsed) (formatBytes s.MemTotal))
                    ]
                    progressBar memPercent Colors.primary
                ]

                // Uptime
                rowSpaced 8.0f [
                    textStyled 12.0f Colors.textDim "Uptime:"
                    textStyled 12.0f Colors.text (formatUptime s.Uptime)
                ]
            ]
        )

// =============================================================================
// App Window - Container for built-in apps
// =============================================================================

type AppWindow = {
    Title: string
    X: int
    Y: int
    Width: int
    Height: int
    Builder: unit -> Widget
    mutable NeedsRedraw: bool
}

/// Create a clock window
let createClockWindow x y =
    {
        Title = "Clock"
        X = x; Y = y
        Width = 250; Height = 150
        Builder = fun () -> dynamic Clock.view
        NeedsRedraw = true
    }

/// Create a system monitor window
let createSystemMonitorWindow x y =
    {
        Title = "System Monitor"
        X = x; Y = y
        Width = 280; Height = 200
        Builder = fun () -> dynamic SystemMonitor.view
        NeedsRedraw = true
    }

// =============================================================================
// Desktop Panel / Taskbar
// =============================================================================

module DesktopPanel =
    open Composit.Ui.Menu

    /// Apps available in the launcher
    let defaultApps = [
        { Name = "Terminal"; Icon = ">_"; Command = "foot" }
        { Name = "Files"; Icon = "\U0001F4C1"; Command = "thunar" }
        { Name = "Browser"; Icon = "\U0001F310"; Command = "firefox" }
        { Name = "Editor"; Icon = "\U0001F4DD"; Command = "gedit" }
    ]

    /// Panel state
    let panelState = createDesktopPanelState()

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

    /// Panel widget builder
    let view () =
        desktopPanel
            panelState
            defaultApps
            (fun app -> onLaunchApp app.Command)
            (fun id -> onFocusWindow id)
            (fun id -> onCloseWindow id)

/// Create a desktop panel window (full width, at top of screen)
let createDesktopPanel screenWidth =
    {
        Title = "Panel"
        X = 0; Y = 0
        Width = screenWidth; Height = 36
        Builder = fun () -> dynamic DesktopPanel.view
        NeedsRedraw = true
    }
