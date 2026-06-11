/// Window Decorations - Server-side window decorations
module Composit.WindowDecorations

open System

// =============================================================================
// Decoration Constants (mutable — synced from theme at startup)
// =============================================================================

let mutable TitleBarHeight = 22
let mutable BorderWidth = 5
let mutable ButtonSize = 12
let ButtonSpacing = 4
let ButtonMargin = 4

/// Whether to use tab-style (BeOS) or full-width (Modern) title bars
let mutable UseTabStyle = true

/// Sync legacy decoration constants from the current UI theme
let syncFromTheme () =
    let t = Composit.Shell.Theme.currentUiTheme()
    TitleBarHeight <- t.TitleBarHeight
    BorderWidth <- t.BorderWidth
    ButtonSize <- t.ButtonSize
    UseTabStyle <- (t.TabStyle = Composit.Shell.Theme.Tab)

// =============================================================================
// Button Rect (replaces SKRect for hit testing)
// =============================================================================

type ButtonRect = {
    Left: float32
    Top: float32
    Width: float32
    Height: float32
}

module ButtonRect =
    let create x y w h = { Left = x; Top = y; Width = w; Height = h }
    let contains (r: ButtonRect) (px: float32) (py: float32) =
        px >= r.Left && px < r.Left + r.Width && py >= r.Top && py < r.Top + r.Height
    let midX (r: ButtonRect) = r.Left + r.Width / 2.0f
    let midY (r: ButtonRect) = r.Top + r.Height / 2.0f

// =============================================================================
// Decoration Geometry
// =============================================================================

type DecorationGeometry = {
    /// Outer bounds including decorations
    OuterX: int
    OuterY: int
    OuterWidth: int
    OuterHeight: int
    /// Title bar/tab bounds
    TitleBarX: int
    TitleBarY: int
    TitleBarWidth: int
    TitleBarHeight: int
    /// Tab width (= TitleBarWidth for full-width, smaller for BeOS tab)
    TabWidth: int
    /// Client area bounds (where content goes)
    ClientX: int
    ClientY: int
    ClientWidth: int
    ClientHeight: int
    /// Button bounds
    CloseButtonRect: ButtonRect
    MaximizeButtonRect: ButtonRect
    MinimizeButtonRect: ButtonRect
}

let private defaultTabWidth (outerWidth: int) (bs: int) =
    min outerWidth (max 176 (bs * 3 + ButtonSpacing * 2 + 136))

/// Calculate decoration geometry with explicit parameters and an optional tab width.
let calculateGeometryWithParamsAndTabWidth (bw: int) (tbh: int) (bs: int) (useTabStyle: bool) (tabWidth: int option) (clientX: int) (clientY: int) (clientWidth: int) (clientHeight: int) : DecorationGeometry =
    let outerX = clientX - bw
    let outerY = clientY - tbh - bw
    let outerWidth = clientWidth + bw * 2
    let outerHeight = clientHeight + tbh + bw * 2

    if useTabStyle then
        // BeOS tab style: short title tab with controls contained inside it.
        let tabW =
            tabWidth
            |> Option.defaultValue (defaultTabWidth outerWidth bs)
            |> max (bs * 3 + ButtonSpacing * 2 + 16)
            |> min outerWidth
        let closeX = float32 (outerX + 4)
        let closeY = float32 (outerY + (tbh - bs) / 2)
        let maxX = float32 (outerX + tabW - bs - 4)
        let maxY = closeY
        let minX = maxX - float32 ButtonSpacing - float32 bs
        let minY = closeY
        {
            OuterX = outerX; OuterY = outerY
            OuterWidth = outerWidth; OuterHeight = outerHeight
            TitleBarX = outerX; TitleBarY = outerY
            TitleBarWidth = tabW; TitleBarHeight = tbh
            TabWidth = tabW
            ClientX = clientX; ClientY = clientY
            ClientWidth = clientWidth; ClientHeight = clientHeight
            CloseButtonRect = ButtonRect.create closeX closeY (float32 bs) (float32 bs)
            MaximizeButtonRect = ButtonRect.create maxX maxY (float32 bs) (float32 bs)
            MinimizeButtonRect = ButtonRect.create minX minY (float32 bs) (float32 bs)
        }
    else
        // Framed full-width styles draw the title bar inside the bevel.
        let titleX = outerX + bw
        let titleY = outerY + bw
        let titleW = max 0 (outerWidth - bw * 2)
        let closeX = float32 (titleX + titleW - ButtonMargin - bs)
        let closeY = float32 (titleY + (tbh - bs) / 2)
        let maxX = closeX - float32 ButtonSpacing - float32 bs
        let maxY = closeY
        let minX = maxX - float32 ButtonSpacing - float32 bs
        let minY = closeY
        {
            OuterX = outerX; OuterY = outerY
            OuterWidth = outerWidth; OuterHeight = outerHeight
            TitleBarX = titleX; TitleBarY = titleY
            TitleBarWidth = titleW; TitleBarHeight = tbh
            TabWidth = titleW
            ClientX = clientX; ClientY = clientY
            ClientWidth = clientWidth; ClientHeight = clientHeight
            CloseButtonRect = ButtonRect.create closeX closeY (float32 bs) (float32 bs)
            MaximizeButtonRect = ButtonRect.create maxX maxY (float32 bs) (float32 bs)
            MinimizeButtonRect = ButtonRect.create minX minY (float32 bs) (float32 bs)
        }

/// Calculate decoration geometry with explicit parameters
let calculateGeometryWithParams (bw: int) (tbh: int) (bs: int) (useTabStyle: bool) (clientX: int) (clientY: int) (clientWidth: int) (clientHeight: int) : DecorationGeometry =
    calculateGeometryWithParamsAndTabWidth bw tbh bs useTabStyle None clientX clientY clientWidth clientHeight

/// Calculate decoration geometry using global constants (backward compat)
let calculateGeometry (clientX: int) (clientY: int) (clientWidth: int) (clientHeight: int) : DecorationGeometry =
    calculateGeometryWithParams BorderWidth TitleBarHeight ButtonSize UseTabStyle clientX clientY clientWidth clientHeight

/// Pixel offset from window origin (top-left of OuterRect) to the client content origin,
/// returned as (leftPad, topPad). The Wm2 style puts decorations on the LEFT so the
/// left pad is wide and the top pad is just the thin top frame.
let clientOffsetForTheme (theme: Composit.Shell.Theme.Theme) : int * int =
    match theme.TabStyle with
    | Composit.Shell.Theme.Wm2 -> theme.TitleBarHeight, theme.BorderWidth + 1
    | _ -> theme.BorderWidth, theme.TitleBarHeight + theme.BorderWidth

/// Calculate decoration geometry for a specific theme with a caller-provided tab width.
let calculateGeometryForThemeWithTabWidth (theme: Composit.Shell.Theme.Theme) (tabWidth: int option) (clientX: int) (clientY: int) (clientWidth: int) (clientHeight: int) : DecorationGeometry =
    match theme.TabStyle with
    | Composit.Shell.Theme.Wm2 ->
        // wm2 source geometry:
        // xIndent = m_tabWidth + FRAME_WIDTH + 1
        // yIndent = FRAME_WIDTH + 1
        let bw = theme.BorderWidth                         // FRAME_WIDTH = 7
        let xIndent = theme.TitleBarHeight                 // m_tabWidth + FRAME_WIDTH + 1
        let yIndent = bw + 1
        let tabVisualWidth = max 12 (xIndent - bw - 1)     // m_tabWidth, normally 20
        let tabTopHeight = 2                               // TAB_TOP_HEIGHT
        let bs = max 1 (tabVisualWidth - tabTopHeight * 2 - 4)
        let outerX = clientX - xIndent
        let outerY = clientY - yIndent
        let outerWidth = clientWidth + xIndent + 1
        let outerHeight = clientHeight + yIndent + 1
        let btnX = float32 (outerX + tabTopHeight + 2)
        let btnY = float32 (outerY + tabTopHeight + 2)
        {
            OuterX = outerX; OuterY = outerY
            OuterWidth = outerWidth; OuterHeight = outerHeight
            TitleBarX = outerX; TitleBarY = outerY
            TitleBarWidth = tabVisualWidth + 2; TitleBarHeight = outerHeight
            TabWidth = tabVisualWidth + 2
            ClientX = clientX; ClientY = clientY
            ClientWidth = clientWidth; ClientHeight = clientHeight
            CloseButtonRect = ButtonRect.create btnX btnY 0.0f 0.0f
            MaximizeButtonRect = ButtonRect.create btnX btnY 0.0f 0.0f
            MinimizeButtonRect = ButtonRect.create btnX btnY (float32 bs) (float32 bs)
        }
    | Composit.Shell.Theme.Motif ->
        let bw = theme.BorderWidth
        let tbh = theme.TitleBarHeight
        let bs = theme.ButtonSize
        let outerX = clientX - bw
        let outerY = clientY - tbh - bw
        let outerWidth = clientWidth + bw * 2
        let outerHeight = clientHeight + tbh + bw * 2
        let titleX = outerX + bw
        let titleY = outerY
        let titleW = max 0 (outerWidth - bw)
        let titleH = tbh + bw
        let closeX = float32 titleX
        let closeY = float32 (outerY + 4)
        let maxX = float32 (outerX + outerWidth - bw - bs - 1)
        let maxY = closeY
        let minX = maxX - 1.0f - float32 bs
        let minY = closeY
        {
            OuterX = outerX; OuterY = outerY
            OuterWidth = outerWidth; OuterHeight = outerHeight
            TitleBarX = titleX; TitleBarY = titleY
            TitleBarWidth = titleW; TitleBarHeight = titleH
            TabWidth = titleW
            ClientX = clientX; ClientY = clientY
            ClientWidth = clientWidth; ClientHeight = clientHeight
            CloseButtonRect = ButtonRect.create closeX closeY (float32 bs) (float32 bs)
            MaximizeButtonRect = ButtonRect.create maxX maxY (float32 bs) (float32 bs)
            MinimizeButtonRect = ButtonRect.create minX minY (float32 bs) (float32 bs)
        }
    | Composit.Shell.Theme.Tab ->
        calculateGeometryWithParamsAndTabWidth theme.BorderWidth theme.TitleBarHeight theme.ButtonSize true tabWidth clientX clientY clientWidth clientHeight
    | _ ->
        calculateGeometryWithParamsAndTabWidth theme.BorderWidth theme.TitleBarHeight theme.ButtonSize false tabWidth clientX clientY clientWidth clientHeight

/// Calculate decoration geometry for a specific theme
let calculateGeometryForTheme (theme: Composit.Shell.Theme.Theme) (clientX: int) (clientY: int) (clientWidth: int) (clientHeight: int) : DecorationGeometry =
    calculateGeometryForThemeWithTabWidth theme None clientX clientY clientWidth clientHeight

// =============================================================================
// Hit Testing
// =============================================================================

type DecorationHit =
    | NoHit
    | TitleBar
    | CloseButton
    | MaximizeButton
    | MinimizeButton
    | Border of ResizeEdge

and ResizeEdge =
    | Top
    | Bottom
    | Left
    | Right
    | TopLeft
    | TopRight
    | BottomLeft
    | BottomRight

/// Hit test a point against decoration areas with explicit border width
let hitTestWithBorderWidth (bw: int) (geom: DecorationGeometry) (x: float) (y: float) : DecorationHit =
    let px = float32 x
    let py = float32 y

    // Check buttons first
    if ButtonRect.contains geom.CloseButtonRect px py then CloseButton
    elif ButtonRect.contains geom.MaximizeButtonRect px py then MaximizeButton
    elif ButtonRect.contains geom.MinimizeButtonRect px py then MinimizeButton
    // Check title bar / tab
    elif x >= float geom.TitleBarX && x < float (geom.TitleBarX + geom.TabWidth) &&
         y >= float geom.TitleBarY && y < float (geom.TitleBarY + geom.TitleBarHeight) then
        TitleBar
    // Check borders for resize
    elif x >= float geom.OuterX && x < float (geom.OuterX + geom.OuterWidth) &&
         y >= float geom.OuterY && y < float (geom.OuterY + geom.OuterHeight) then
        let grabZone = max bw 4  // ensure at least 4px grab zone for thin borders
        let onLeft = x < float (geom.OuterX + grabZone)
        let onRight = x >= float (geom.OuterX + geom.OuterWidth - grabZone)
        let onTop = y < float (geom.OuterY + grabZone)
        let onBottom = y >= float (geom.OuterY + geom.OuterHeight - grabZone)

        if onTop && onLeft then Border TopLeft
        elif onTop && onRight then Border TopRight
        elif onBottom && onLeft then Border BottomLeft
        elif onBottom && onRight then Border BottomRight
        elif onTop then Border Top
        elif onBottom then Border Bottom
        elif onLeft then Border Left
        elif onRight then Border Right
        else NoHit
    else NoHit

/// Hit test using global BorderWidth (backward compat)
let hitTest (geom: DecorationGeometry) (x: float) (y: float) : DecorationHit =
    hitTestWithBorderWidth BorderWidth geom x y
