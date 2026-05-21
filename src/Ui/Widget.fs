/// Widget types for the UI framework
/// Flexbox-style layout with minimal widget set
module Composit.Ui.Widget

open Renderer

// =============================================================================
// Basic Types
// =============================================================================

type Size = { Width: float32; Height: float32 }
type Rect = { X: float32; Y: float32; Width: float32; Height: float32 }

module Rect =
    let contains r x y =
        x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height

type EdgeInsets = { Left: float32; Top: float32; Right: float32; Bottom: float32 }

module EdgeInsets =
    let zero = { Left = 0.0f; Top = 0.0f; Right = 0.0f; Bottom = 0.0f }
    let all v = { Left = v; Top = v; Right = v; Bottom = v }
    let xy h v = { Left = h; Top = v; Right = h; Bottom = v }

// =============================================================================
// Alignment
// =============================================================================

type MainAlign = MStart | MCenter | MEnd | MSpaceBetween
type CrossAlign = CStart | CCenter | CEnd | CStretch

// =============================================================================
// Colors
// =============================================================================

module Colors =
    let private initialTheme = Theme.currentUiTheme()
    let transparent = Color.rgba 0uy 0uy 0uy 0uy
    let white = Color.white
    let black = Color.black
    let gray = Color.rgb 128uy 128uy 128uy
    let mutable darkGray = initialTheme.MidShadow
    let mutable surface = initialTheme.SurfaceColor
    let mutable surfaceLight = initialTheme.SurfaceLight
    let mutable primary = initialTheme.PrimaryColor
    let mutable primaryHover = initialTheme.PrimaryHover
    let mutable text = initialTheme.TextColor
    let mutable textDim = initialTheme.TextDimColor
    let mutable success = initialTheme.SuccessColor
    let mutable warning = initialTheme.WarningColor
    let mutable error = initialTheme.ErrorColor

    let applyTheme (t: Theme.Theme) =
        darkGray <- t.MidShadow
        surface <- t.SurfaceColor
        surfaceLight <- t.SurfaceLight
        primary <- t.PrimaryColor
        primaryHover <- t.PrimaryHover
        text <- t.TextColor
        textDim <- t.TextDimColor
        success <- t.SuccessColor
        warning <- t.WarningColor
        error <- t.ErrorColor

// =============================================================================
// Widget Tree
// =============================================================================

/// Reference to client surface buffer data
type SurfaceBuffer = {
    Data: nativeint          // Pointer to pixel data (BGRA8888)
    Width: int
    Height: int
    Stride: int
}

type Widget =
    // Layout
    | Row of MainAlign * CrossAlign * float32 * Widget list    // main, cross, spacing, children
    | Column of MainAlign * CrossAlign * float32 * Widget list
    | Padding of EdgeInsets * Widget
    | Center of Widget
    | SizedBox of float32 option * float32 option * Widget     // width, height, child
    | Expanded of int * Widget                                  // flex factor, child

    // Primitives
    | Box of Color * float32 * Widget                        // color, cornerRadius, child
    | Text of string * float32 * Color * bool                // text, size, color, bold
    | Image of SurfaceBuffer                                   // client surface (dmabuf or shm)
    | Empty

    // Interactive
    | Clickable of (unit -> unit) * Widget
    | Hoverable of (bool -> unit) * Widget

    // Reactive (rebuilds when signals change)
    | Dynamic of (unit -> Widget)

// =============================================================================
// Widget DSL
// =============================================================================

// Layout
let row children = Row(MStart, CStart, 0.0f, children)
let rowSpaced spacing children = Row(MStart, CStart, spacing, children)
let rowCenter children = Row(MCenter, CCenter, 0.0f, children)
let rowAlign main cross spacing children = Row(main, cross, spacing, children)

let column children = Column(MStart, CStart, 0.0f, children)
let columnSpaced spacing children = Column(MStart, CStart, spacing, children)
let columnCenter children = Column(MCenter, CCenter, 0.0f, children)
let columnAlign main cross spacing children = Column(main, cross, spacing, children)

let padding insets child = Padding(insets, child)
let pad amount child = Padding(EdgeInsets.all amount, child)
let padXY h v child = Padding(EdgeInsets.xy h v, child)

let center child = Center(child)
let sized w h child = SizedBox(Some w, Some h, child)
let sizedW w child = SizedBox(Some w, None, child)
let sizedH h child = SizedBox(None, Some h, child)
let expanded child = Expanded(1, child)
let flex factor child = Expanded(factor, child)

// Primitives
let box color child = Box(color, 0.0f, child)
let rounded radius color child = Box(color, radius, child)
let text s = Text(s, 14.0f, Colors.text, false)
let textSized size s = Text(s, size, Colors.text, false)
let textStyled size color s = Text(s, size, color, false)
let textBold s = Text(s, 14.0f, Colors.text, true)
let textBoldStyled size color s = Text(s, size, color, true)
let image buffer = Image(buffer)
let empty = Empty

// Interactive
let clickable onClick child = Clickable(onClick, child)
let hoverable onHover child = Hoverable(onHover, child)

// Reactive
let dynamic builder = Dynamic(builder)

// =============================================================================
// Compound Widgets
// =============================================================================

open Composit.Ui.Reactive

/// Simple button with hover effect
let button label onClick =
    let hovered = signal false
    dynamic (fun () ->
        let bg = if hovered.Value then Colors.primaryHover else Colors.primary
        hoverable (fun h -> hovered.Value <- h)
            (clickable onClick
                (rounded 4.0f bg
                    (padXY 16.0f 8.0f
                        (textStyled 14.0f Colors.white label)))))

/// Card with surface background
let card child =
    rounded 8.0f Colors.surface (pad 16.0f child)

/// Labeled value display
let labeledValue label value =
    column [
        textStyled 12.0f Colors.textDim label
        textSized 18.0f value
    ]

/// Progress bar
let progressBar (progress: float32) color =
    let width = 200.0f
    let height = 8.0f
    sizedW width (
        rounded 4.0f Colors.darkGray (
            SizedBox(Some (width * (min 1.0f (max 0.0f progress))), Some height,
                rounded 4.0f color empty)
        )
    )

/// Divider line
let divider =
    sizedH 1.0f (box Colors.darkGray empty)

/// BeOS-style raised 3D button
let beosButton label onClick =
    let hovered = signal false
    dynamic (fun () ->
        let t = Theme.currentUiTheme()
        let bg = if hovered.Value then t.MidHighlight else t.ControlBg
        hoverable (fun h -> hovered.Value <- h)
            (clickable onClick
                (box bg
                    (padXY 16.0f 6.0f
                        (textStyled 14.0f t.TextColor label)))))

/// BeOS-style beveled panel (inset frame around content)
let beosPanel child =
    let t = Theme.currentUiTheme()
    box t.Shadow (
        Padding({ Left = 1.0f; Top = 1.0f; Right = 0.0f; Bottom = 0.0f },
            box t.MidShadow (
                Padding({ Left = 1.0f; Top = 1.0f; Right = 0.0f; Bottom = 0.0f },
                    box t.Highlight (
                        Padding({ Left = 0.0f; Top = 0.0f; Right = 1.0f; Bottom = 1.0f },
                            box t.MidHighlight (
                                Padding({ Left = 0.0f; Top = 0.0f; Right = 1.0f; Bottom = 1.0f },
                                    box t.DocumentBg (pad 8.0f child)))))))))

/// Color swatch
let colorSwatch color =
    sized 24.0f 24.0f (box color empty)
