/// Window Decorations - Server-side window decorations using SkiaSharp
module Composit.WindowDecorations

open System
open SkiaSharp

// =============================================================================
// Decoration Constants
// =============================================================================

let TitleBarHeight = 24
let BorderWidth = 2
let ButtonSize = 16
let ButtonSpacing = 4
let ButtonMargin = 4

// =============================================================================
// Colors
// =============================================================================

module Colors =
    // Active window
    let ActiveTitleBar = SKColor(0x40uy, 0x40uy, 0x50uy)
    let ActiveBorder = SKColor(0x60uy, 0x60uy, 0x80uy)
    let ActiveTitle = SKColors.White

    // Inactive window
    let InactiveTitleBar = SKColor(0x30uy, 0x30uy, 0x38uy)
    let InactiveBorder = SKColor(0x40uy, 0x40uy, 0x48uy)
    let InactiveTitle = SKColor(0x80uy, 0x80uy, 0x80uy)

    // Buttons
    let CloseButton = SKColor(0xE0uy, 0x50uy, 0x50uy)
    let CloseButtonHover = SKColor(0xF0uy, 0x60uy, 0x60uy)
    let MaximizeButton = SKColor(0x50uy, 0xB0uy, 0x50uy)
    let MaximizeButtonHover = SKColor(0x60uy, 0xC0uy, 0x60uy)
    let MinimizeButton = SKColor(0xE0uy, 0xB0uy, 0x30uy)
    let MinimizeButtonHover = SKColor(0xF0uy, 0xC0uy, 0x40uy)

// =============================================================================
// Decoration Geometry
// =============================================================================

type DecorationGeometry = {
    /// Outer bounds including decorations
    OuterX: int
    OuterY: int
    OuterWidth: int
    OuterHeight: int
    /// Title bar bounds
    TitleBarX: int
    TitleBarY: int
    TitleBarWidth: int
    TitleBarHeight: int
    /// Client area bounds (where content goes)
    ClientX: int
    ClientY: int
    ClientWidth: int
    ClientHeight: int
    /// Button bounds
    CloseButtonRect: SKRect
    MaximizeButtonRect: SKRect
    MinimizeButtonRect: SKRect
}

/// Calculate decoration geometry for a window
let calculateGeometry (clientX: int) (clientY: int) (clientWidth: int) (clientHeight: int) : DecorationGeometry =
    let outerX = clientX - BorderWidth
    let outerY = clientY - TitleBarHeight - BorderWidth
    let outerWidth = clientWidth + BorderWidth * 2
    let outerHeight = clientHeight + TitleBarHeight + BorderWidth * 2

    let titleBarX = outerX
    let titleBarY = outerY
    let titleBarWidth = outerWidth

    // Buttons are on the right side of the title bar
    let closeX = float32 (outerX + outerWidth - ButtonMargin - ButtonSize)
    let closeY = float32 (outerY + (TitleBarHeight - ButtonSize) / 2)

    let maxX = closeX - float32 ButtonSpacing - float32 ButtonSize
    let maxY = closeY

    let minX = maxX - float32 ButtonSpacing - float32 ButtonSize
    let minY = closeY

    {
        OuterX = outerX
        OuterY = outerY
        OuterWidth = outerWidth
        OuterHeight = outerHeight
        TitleBarX = titleBarX
        TitleBarY = titleBarY
        TitleBarWidth = titleBarWidth
        TitleBarHeight = TitleBarHeight
        ClientX = clientX
        ClientY = clientY
        ClientWidth = clientWidth
        ClientHeight = clientHeight
        CloseButtonRect = SKRect.Create(closeX, closeY, float32 ButtonSize, float32 ButtonSize)
        MaximizeButtonRect = SKRect.Create(maxX, maxY, float32 ButtonSize, float32 ButtonSize)
        MinimizeButtonRect = SKRect.Create(minX, minY, float32 ButtonSize, float32 ButtonSize)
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

    // Check buttons first
    if geom.CloseButtonRect.Contains(px, py) then CloseButton
    elif geom.MaximizeButtonRect.Contains(px, py) then MaximizeButton
    elif geom.MinimizeButtonRect.Contains(px, py) then MinimizeButton
    // Check title bar (excluding buttons)
    elif x >= float geom.TitleBarX && x < float (geom.TitleBarX + geom.TitleBarWidth) &&
         y >= float geom.TitleBarY && y < float (geom.TitleBarY + geom.TitleBarHeight) then
        TitleBar
    // Check borders for resize
    elif x >= float geom.OuterX && x < float (geom.OuterX + geom.OuterWidth) &&
         y >= float geom.OuterY && y < float (geom.OuterY + geom.OuterHeight) then
        // Determine which edge/corner
        let onLeft = x < float (geom.OuterX + BorderWidth * 2)
        let onRight = x >= float (geom.OuterX + geom.OuterWidth - BorderWidth * 2)
        let onTop = y < float (geom.OuterY + BorderWidth * 2)
        let onBottom = y >= float (geom.OuterY + geom.OuterHeight - BorderWidth * 2)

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

// =============================================================================
// Drawing
// =============================================================================

/// Draw window decoration frame
let drawDecoration (canvas: SKCanvas) (geom: DecorationGeometry) (title: string) (isActive: bool) =
    use paint = new SKPaint()
    paint.IsAntialias <- true

    // Choose colors based on focus state
    let titleBarColor = if isActive then Colors.ActiveTitleBar else Colors.InactiveTitleBar
    let borderColor = if isActive then Colors.ActiveBorder else Colors.InactiveBorder
    let titleColor = if isActive then Colors.ActiveTitle else Colors.InactiveTitle

    // Draw outer border/shadow
    paint.Color <- borderColor
    paint.Style <- SKPaintStyle.Fill
    let outerRect = SKRect.Create(
        float32 geom.OuterX, float32 geom.OuterY,
        float32 geom.OuterWidth, float32 geom.OuterHeight)
    canvas.DrawRoundRect(outerRect, 4.0f, 4.0f, paint)

    // Draw title bar
    paint.Color <- titleBarColor
    let titleRect = SKRect.Create(
        float32 (geom.OuterX + BorderWidth), float32 (geom.OuterY + BorderWidth),
        float32 (geom.OuterWidth - BorderWidth * 2), float32 TitleBarHeight)
    canvas.DrawRoundRect(titleRect, 2.0f, 2.0f, paint)

    // Draw client area background (usually overwritten by client content)
    paint.Color <- SKColor(0x20uy, 0x20uy, 0x28uy)
    let clientRect = SKRect.Create(
        float32 geom.ClientX, float32 geom.ClientY,
        float32 geom.ClientWidth, float32 geom.ClientHeight)
    canvas.DrawRect(clientRect, paint)

    // Draw title text
    paint.Color <- titleColor
    paint.TextSize <- 12.0f
    paint.Typeface <- SKTypeface.Default
    let titleX = float32 (geom.TitleBarX + 8)
    let titleY = float32 (geom.TitleBarY + TitleBarHeight / 2 + 4)
    // Clip title to not overlap buttons
    let maxTitleWidth = geom.MinimizeButtonRect.Left - float32 geom.TitleBarX - 16.0f
    if maxTitleWidth > 0.0f then
        canvas.Save() |> ignore
        canvas.ClipRect(SKRect.Create(titleX, float32 geom.TitleBarY, maxTitleWidth, float32 TitleBarHeight))
        canvas.DrawText(title, titleX, titleY, paint)
        canvas.Restore()

    // Draw window control buttons
    // Close button (X)
    paint.Color <- Colors.CloseButton
    canvas.DrawRoundRect(geom.CloseButtonRect, 2.0f, 2.0f, paint)
    paint.Color <- SKColors.White
    paint.StrokeWidth <- 1.5f
    paint.Style <- SKPaintStyle.Stroke
    let cx = geom.CloseButtonRect.MidX
    let cy = geom.CloseButtonRect.MidY
    let d = 4.0f
    canvas.DrawLine(cx - d, cy - d, cx + d, cy + d, paint)
    canvas.DrawLine(cx + d, cy - d, cx - d, cy + d, paint)

    // Maximize button (square)
    paint.Style <- SKPaintStyle.Fill
    paint.Color <- Colors.MaximizeButton
    canvas.DrawRoundRect(geom.MaximizeButtonRect, 2.0f, 2.0f, paint)
    paint.Color <- SKColors.White
    paint.Style <- SKPaintStyle.Stroke
    paint.StrokeWidth <- 1.5f
    let mx = geom.MaximizeButtonRect.MidX
    let my = geom.MaximizeButtonRect.MidY
    let innerRect = SKRect.Create(mx - 4.0f, my - 4.0f, 8.0f, 8.0f)
    canvas.DrawRect(innerRect, paint)

    // Minimize button (line)
    paint.Style <- SKPaintStyle.Fill
    paint.Color <- Colors.MinimizeButton
    canvas.DrawRoundRect(geom.MinimizeButtonRect, 2.0f, 2.0f, paint)
    paint.Color <- SKColors.White
    paint.StrokeWidth <- 1.5f
    let nx = geom.MinimizeButtonRect.MidX
    let ny = geom.MinimizeButtonRect.MidY
    canvas.DrawLine(nx - 4.0f, ny, nx + 4.0f, ny, paint)

    paint.Style <- SKPaintStyle.Fill

/// Draw decorations directly to a pixel buffer (for software rendering)
let drawDecorationToBuffer (pixels: Span<uint32>) (width: int) (height: int)
                           (geom: DecorationGeometry) (title: string) (isActive: bool) =
    // Create a temporary SkiaSharp surface to draw decorations
    let info = SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul)
    use surface = SKSurface.Create(info)
    let canvas = surface.Canvas

    // Clear to transparent
    canvas.Clear(SKColors.Transparent)

    // Draw the decoration
    drawDecoration canvas geom title isActive

    // Read back only the affected pixels and composite
    use pixmap = surface.PeekPixels()
    if pixmap <> null then
        let srcPtr = pixmap.GetPixels()
        for y in max 0 geom.OuterY .. min (height - 1) (geom.OuterY + geom.OuterHeight - 1) do
            for x in max 0 geom.OuterX .. min (width - 1) (geom.OuterX + geom.OuterWidth - 1) do
                // Skip the client area (will be drawn by client)
                if not (x >= geom.ClientX && x < geom.ClientX + geom.ClientWidth &&
                        y >= geom.ClientY && y < geom.ClientY + geom.ClientHeight) then
                    let srcIdx = y * width + x
                    let srcPixel = NativeInterop.NativePtr.get (NativeInterop.NativePtr.ofNativeInt<uint32> srcPtr) srcIdx
                    let srcA = (srcPixel >>> 24) &&& 0xFFu
                    if srcA > 0u then
                        if srcA = 255u then
                            pixels.[srcIdx] <- srcPixel
                        else
                            // Alpha blend
                            let dstPixel = pixels.[srcIdx]
                            let srcR = (srcPixel >>> 16) &&& 0xFFu
                            let srcG = (srcPixel >>> 8) &&& 0xFFu
                            let srcB = srcPixel &&& 0xFFu
                            let dstR = (dstPixel >>> 16) &&& 0xFFu
                            let dstG = (dstPixel >>> 8) &&& 0xFFu
                            let dstB = dstPixel &&& 0xFFu
                            let invA = 255u - srcA
                            let outR = (srcR * srcA + dstR * invA) / 255u
                            let outG = (srcG * srcA + dstG * invA) / 255u
                            let outB = (srcB * srcA + dstB * invA) / 255u
                            pixels.[srcIdx] <- 0xFF000000u ||| (outR <<< 16) ||| (outG <<< 8) ||| outB
