/// Menu widgets for the UI framework
/// Includes dropdown menus, context menus, and taskbar/panel
module Composit.Ui.Menu

open SkiaSharp
open Composit.Ui.Reactive
open Composit.Ui.Widget

// =============================================================================
// Menu Colors (slightly different from base widget colors)
// =============================================================================

module MenuColors =
    let menuBg = SKColor(35uy, 35uy, 45uy)
    let menuBgHover = SKColor(55uy, 55uy, 70uy)
    let menuBorder = SKColor(60uy, 60uy, 70uy)
    let panelBg = SKColor(25uy, 25uy, 32uy, 230uy)  // Semi-transparent
    let separator = SKColor(50uy, 50uy, 60uy)
    let accentBlue = SKColor(88uy, 166uy, 255uy)

// =============================================================================
// Menu Item Types
// =============================================================================

type MenuAction =
    | Click of (unit -> unit)
    | Submenu of MenuItem list
    | Separator

and MenuItem = {
    Label: string
    Icon: string option  // Unicode emoji or text icon
    Shortcut: string option
    Action: MenuAction
    Enabled: bool
}

/// Create a simple menu item
let menuItem label action =
    { Label = label; Icon = None; Shortcut = None; Action = Click action; Enabled = true }

/// Create a menu item with icon
let menuItemIcon icon label action =
    { Label = label; Icon = Some icon; Shortcut = None; Action = Click action; Enabled = true }

/// Create a menu item with shortcut display
let menuItemShortcut label shortcut action =
    { Label = label; Icon = None; Shortcut = Some shortcut; Action = Click action; Enabled = true }

/// Create a submenu
let submenu label items =
    { Label = label; Icon = None; Shortcut = Some "\u25B6"; Action = Submenu items; Enabled = true }

/// Create a separator
let menuSeparator =
    { Label = ""; Icon = None; Shortcut = None; Action = Separator; Enabled = true }

/// Disable a menu item
let disabled item = { item with Enabled = false }

// =============================================================================
// Menu Item Widget
// =============================================================================

let private menuItemWidget closeMenu (item: MenuItem) =
    match item.Action with
    | Separator ->
        padXY 8.0f 4.0f (sizedH 1.0f (box MenuColors.separator empty))
    | _ ->
        let hovered = signal false
        dynamic (fun () ->
            let bg = if hovered.Value && item.Enabled then MenuColors.menuBgHover else Colors.transparent
            let textColor = if item.Enabled then Colors.text else Colors.textDim
            hoverable (fun h -> hovered.Value <- h)
                (clickable (fun () ->
                    if item.Enabled then
                        match item.Action with
                        | Click action ->
                            closeMenu()
                            action()
                        | Submenu _ -> ()
                        | Separator -> ())
                    (box bg
                        (padXY 12.0f 8.0f
                            (rowAlign MStart CCenter 8.0f [
                                // Icon (fixed width for alignment)
                                sizedW 20.0f (
                                    match item.Icon with
                                    | Some icon -> textStyled 14.0f textColor icon
                                    | None -> empty
                                )
                                // Label
                                expanded (textStyled 14.0f textColor item.Label)
                                // Shortcut
                                match item.Shortcut with
                                | Some sc -> textStyled 12.0f Colors.textDim sc
                                | None -> empty
                            ])))))

// =============================================================================
// Dropdown Menu
// =============================================================================

/// State for a dropdown menu
type DropdownState = {
    IsOpen: Signal<bool>
}

let createDropdownState () = {
    IsOpen = signal false
}

/// Dropdown menu widget
let dropdown (state: DropdownState) label (items: MenuItem list) =
    let buttonHovered = signal false
    dynamic (fun () ->
        let isOpen = state.IsOpen.Value
        let bg =
            if isOpen then MenuColors.accentBlue
            elif buttonHovered.Value then MenuColors.menuBgHover
            else Colors.transparent

        column [
            // Button
            hoverable (fun h -> buttonHovered.Value <- h)
                (clickable (fun () -> state.IsOpen.Value <- not state.IsOpen.Value)
                    (box bg
                        (padXY 12.0f 6.0f
                            (rowSpaced 4.0f [
                                textStyled 14.0f Colors.text label
                                textStyled 10.0f Colors.textDim (if isOpen then "\u25B2" else "\u25BC")
                            ]))))

            // Menu popup
            if isOpen then
                rounded 4.0f MenuColors.menuBg (
                    Padding({ Left = 1.0f; Top = 1.0f; Right = 1.0f; Bottom = 1.0f },
                        rounded 4.0f MenuColors.menuBorder (
                            pad 4.0f (
                                sizedW 200.0f (
                                    column [
                                        for item in items ->
                                            menuItemWidget (fun () -> state.IsOpen.Value <- false) item
                                    ]
                                )
                            )
                        )
                    )
                )
            else empty
        ]
    )

// =============================================================================
// Panel / Taskbar
// =============================================================================

type PanelPosition = Top | Bottom

/// Panel button (for app launcher, etc.)
let panelButton icon tooltip onClick =
    let hovered = signal false
    dynamic (fun () ->
        let bg = if hovered.Value then MenuColors.menuBgHover else Colors.transparent
        hoverable (fun h -> hovered.Value <- h)
            (clickable onClick
                (rounded 4.0f bg
                    (padXY 10.0f 6.0f
                        (textStyled 18.0f Colors.text icon)))))

/// Panel with app launcher and status area
let panel position height (leftItems: Widget list) (centerItems: Widget list) (rightItems: Widget list) =
    box MenuColors.panelBg (
        sizedH height (
            padXY 8.0f 0.0f (
                rowAlign MSpaceBetween CCenter 0.0f [
                    // Left section
                    rowSpaced 4.0f leftItems

                    // Center section (if any)
                    rowSpaced 8.0f centerItems

                    // Right section
                    rowSpaced 4.0f rightItems
                ]
            )
        )
    )

// =============================================================================
// App Launcher Menu
// =============================================================================

type AppInfo = {
    Name: string
    Icon: string
    Command: string
}

type AppLauncherState = {
    IsOpen: Signal<bool>
    SearchQuery: Signal<string>
}

let createAppLauncherState () = {
    IsOpen = signal false
    SearchQuery = signal ""
}

let private appEntry (launcher: AppInfo -> unit) closeLauncher (app: AppInfo) =
    let hovered = signal false
    dynamic (fun () ->
        let bg = if hovered.Value then MenuColors.menuBgHover else Colors.transparent
        hoverable (fun h -> hovered.Value <- h)
            (clickable (fun () -> closeLauncher(); launcher app)
                (box bg
                    (padXY 12.0f 10.0f
                        (rowSpaced 12.0f [
                            textStyled 24.0f Colors.text app.Icon
                            columnSpaced 2.0f [
                                textStyled 14.0f Colors.text app.Name
                                textStyled 11.0f Colors.textDim app.Command
                            ]
                        ])))))

/// App launcher widget
let appLauncher (state: AppLauncherState) (apps: AppInfo list) (launcher: AppInfo -> unit) =
    let closeLauncher () = state.IsOpen.Value <- false

    dynamic (fun () ->
        if state.IsOpen.Value then
            rounded 8.0f MenuColors.menuBg (
                pad 12.0f (
                    sizedW 300.0f (
                        columnSpaced 12.0f [
                            // Header
                            rowSpaced 8.0f [
                                textStyled 18.0f Colors.text "\u2318"
                                textBoldStyled 16.0f Colors.text "Applications"
                            ]

                            divider

                            // App list
                            columnSpaced 4.0f [
                                for app in apps ->
                                    appEntry launcher closeLauncher app
                            ]
                        ]
                    )
                )
            )
        else empty
    )

// =============================================================================
// Window List (taskbar buttons for open windows)
// =============================================================================

type WindowInfo = {
    Id: int
    Title: string
    AppId: string
    Focused: bool
}

let windowButton (info: WindowInfo) (onClick: int -> unit) (onClose: int -> unit) =
    let hovered = signal false
    dynamic (fun () ->
        let bg =
            if info.Focused then MenuColors.accentBlue
            elif hovered.Value then MenuColors.menuBgHover
            else SKColor(45uy, 45uy, 55uy)

        hoverable (fun h -> hovered.Value <- h)
            (clickable (fun () -> onClick info.Id)
                (rounded 4.0f bg
                    (padXY 10.0f 5.0f
                        (rowSpaced 6.0f [
                            // Truncate long titles
                            let title = if info.Title.Length > 15 then info.Title.Substring(0, 12) + "..." else info.Title
                            textStyled 12.0f Colors.text title

                            // Close button (only on hover)
                            if hovered.Value then
                                clickable (fun () -> onClose info.Id)
                                    (textStyled 12.0f Colors.textDim "\u2715")
                            else empty
                        ])))))

/// Taskbar window list
let windowList (windows: WindowInfo list) (onClick: int -> unit) (onClose: int -> unit) =
    rowSpaced 4.0f [
        for win in windows ->
            windowButton win onClick onClose
    ]

// =============================================================================
// Status Area (system tray equivalent)
// =============================================================================

let statusArea (clockText: string) =
    rowSpaced 8.0f [
        // Separator
        yield sizedW 1.0f (sizedH 20.0f (box MenuColors.separator empty))
        // Clock
        yield textStyled 13.0f Colors.text clockText
    ]

// =============================================================================
// Complete Desktop Panel
// =============================================================================

type DesktopPanelState = {
    LauncherState: AppLauncherState
    Windows: RefSignal<WindowInfo list>
    ClockText: Signal<string>
}

let createDesktopPanelState () = {
    LauncherState = createAppLauncherState()
    Windows = refSignal []
    ClockText = signal ""
}

/// Complete desktop panel with launcher, window list, and status area
let desktopPanel (state: DesktopPanelState) (apps: AppInfo list) launcher windowClick windowClose =
    let toggleLauncher () =
        state.LauncherState.IsOpen.Value <- not state.LauncherState.IsOpen.Value

    dynamic (fun () ->
        columnSpaced 0.0f [
            // App launcher popup (above panel)
            appLauncher state.LauncherState apps launcher

            // Panel bar
            panel Top 36.0f
                // Left: App launcher button
                [ panelButton "\u2630" "Applications" toggleLauncher ]
                // Center: Window list
                [ dynamic (fun () -> windowList state.Windows.Value windowClick windowClose) ]
                // Right: Status area
                [ dynamic (fun () -> statusArea state.ClockText.Value) ]
        ]
    )
