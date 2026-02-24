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

/// Sync decoration constants from the active theme
let syncFromTheme () =
    let t = Composit.Ui.Theme.active
    TitleBarHeight <- t.TitleBarHeight
    BorderWidth <- t.BorderWidth
    ButtonSize <- t.ButtonSize
    UseTabStyle <- (t.TabStyle = Composit.Ui.Theme.Tab)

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

/// Calculate decoration geometry for a window
let calculateGeometry (clientX: int) (clientY: int) (clientWidth: int) (clientHeight: int) : DecorationGeometry =
    let bw = BorderWidth
    let tbh = TitleBarHeight
    let bs = ButtonSize
    let outerX = clientX - bw
    let outerY = clientY - tbh - bw
    let outerWidth = clientWidth + bw * 2
    let outerHeight = clientHeight + tbh + bw * 2

    if UseTabStyle then
        // BeOS tab style: close on left, zoom on right
        let closeX = float32 (outerX + 4)
        let closeY = float32 (outerY + (tbh - bs) / 2)
        let maxX = float32 (outerX + outerWidth - bs - 4)
        let maxY = closeY
        let minX = maxX - float32 ButtonSpacing - float32 bs
        let minY = closeY
        {
            OuterX = outerX; OuterY = outerY
            OuterWidth = outerWidth; OuterHeight = outerHeight
            TitleBarX = outerX; TitleBarY = outerY
            TitleBarWidth = outerWidth; TitleBarHeight = tbh
            TabWidth = outerWidth
            ClientX = clientX; ClientY = clientY
            ClientWidth = clientWidth; ClientHeight = clientHeight
            CloseButtonRect = ButtonRect.create closeX closeY (float32 bs) (float32 bs)
            MaximizeButtonRect = ButtonRect.create maxX maxY (float32 bs) (float32 bs)
            MinimizeButtonRect = ButtonRect.create minX minY (float32 bs) (float32 bs)
        }
    else
        // Modern full-width title bar with buttons on right
        let closeX = float32 (outerX + outerWidth - ButtonMargin - bs)
        let closeY = float32 (outerY + (tbh - bs) / 2)
        let maxX = closeX - float32 ButtonSpacing - float32 bs
        let maxY = closeY
        let minX = maxX - float32 ButtonSpacing - float32 bs
        let minY = closeY
        {
            OuterX = outerX; OuterY = outerY
            OuterWidth = outerWidth; OuterHeight = outerHeight
            TitleBarX = outerX; TitleBarY = outerY
            TitleBarWidth = outerWidth; TitleBarHeight = tbh
            TabWidth = outerWidth
            ClientX = clientX; ClientY = clientY
            ClientWidth = clientWidth; ClientHeight = clientHeight
            CloseButtonRect = ButtonRect.create closeX closeY (float32 bs) (float32 bs)
            MaximizeButtonRect = ButtonRect.create maxX maxY (float32 bs) (float32 bs)
            MinimizeButtonRect = ButtonRect.create minX minY (float32 bs) (float32 bs)
        }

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

/// Hit test a point against decoration areas
let hitTest (geom: DecorationGeometry) (x: float) (y: float) : DecorationHit =
    let px = float32 x
    let py = float32 y
    let bw = BorderWidth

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
        let onLeft = x < float (geom.OuterX + bw * 2)
        let onRight = x >= float (geom.OuterX + geom.OuterWidth - bw * 2)
        let onTop = y < float (geom.OuterY + bw * 2)
        let onBottom = y >= float (geom.OuterY + geom.OuterHeight - bw * 2)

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
