/// Layout calculation and rendering
module Composit.Ui.Layout

open System
open Renderer
open Composit.Ui.Widget

/// Helper to create Renderer.Rect (since Widget.Rect shadows it)
let inline rendererRect x y w h : Renderer.Types.Rect = { Pos = vec2 x y; Size = vec2 w h }

// =============================================================================
// Shared Font (loaded once, used by measure + paint)
// =============================================================================

let mutable private uiFont : Text.FontData option = None

let ensureFont () =
    match uiFont with
    | Some f -> f
    | None ->
        let fontPath =
            [ IO.Path.Combine(Environment.CurrentDirectory, "NotoSans-Regular.ttf")
              IO.Path.Combine(AppContext.BaseDirectory, "NotoSans-Regular.ttf")
              IO.Path.GetFullPath(IO.Path.Combine(Environment.CurrentDirectory, "..", "renderer", "NotoSans-Regular.ttf"))
              "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf"
              "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
              "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf" ]
            |> List.tryFind IO.File.Exists
            |> Option.defaultValue "./NotoSans-Regular.ttf"
        let f = Text.loadFontFile fontPath
        uiFont <- Some f
        f

// =============================================================================
// Layout Constraints
// =============================================================================

type Constraints = {
    MinW: float32; MaxW: float32
    MinH: float32; MaxH: float32
}

module Constraints =
    let unbounded = { MinW = 0.0f; MaxW = infinityf; MinH = 0.0f; MaxH = infinityf }
    let tight w h = { MinW = w; MaxW = w; MinH = h; MaxH = h }
    let loose w h = { MinW = 0.0f; MaxW = w; MinH = 0.0f; MaxH = h }

// =============================================================================
// Layout Node (computed layout)
// =============================================================================

type LayoutNode = {
    Widget: Widget
    Bounds: Rect
    Children: LayoutNode list
    OnClick: (unit -> unit) option
    OnHover: (bool -> unit) option
}

// =============================================================================
// Measure Pass
// =============================================================================

let rec measure (widget: Widget) (c: Constraints) : Size =
    match widget with
    | Empty -> { Width = 0.0f; Height = 0.0f }

    | Text(content, fontSize, _, _bold) ->
        let font = ensureFont()
        let w = float32 (Text.measureWidth font (float fontSize) content)
        let asc = float32 (abs (Text.ascender font (float fontSize)))
        let desc = float32 (abs (Text.descender font (float fontSize)))
        let h = asc + desc
        { Width = min w c.MaxW; Height = min h c.MaxH }

    | Image(buffer) ->
        { Width = min (float32 buffer.Width) c.MaxW; Height = min (float32 buffer.Height) c.MaxH }

    | Box(_, _, child) -> measure child c

    | Padding(insets, child) ->
        let inner = { c with MaxW = c.MaxW - insets.Left - insets.Right; MaxH = c.MaxH - insets.Top - insets.Bottom }
        let s = measure child inner
        { Width = s.Width + insets.Left + insets.Right; Height = s.Height + insets.Top + insets.Bottom }

    | Center(child) -> measure child c

    | SizedBox(w, h, child) ->
        let cw = w |> Option.defaultValue c.MaxW
        let ch = h |> Option.defaultValue c.MaxH
        let s = measure child { c with MaxW = cw; MaxH = ch }
        { Width = w |> Option.defaultValue s.Width; Height = h |> Option.defaultValue s.Height }

    | Expanded(_, child) ->
        measure child { c with MinW = 0.0f; MinH = 0.0f }

    | Row(_, _, spacing, children) | Column(_, _, spacing, children) ->
        let isRow = match widget with Row _ -> true | _ -> false
        measureStack isRow spacing children c

    | Clickable(_, child) | Hoverable(_, child) -> measure child c

    | Dynamic(builder) -> measure (builder()) c

and measureStack isRow spacing children c : Size =
    let n = children.Length
    let totalSpacing = if n > 1 then spacing * float32 (n - 1) else 0.0f

    // Find expanded children
    let expandedTotal = children |> List.sumBy (function Expanded(f, _) -> f | _ -> 0)

    // Measure non-expanded first
    let mutable usedMain = totalSpacing
    let mutable maxCross = 0.0f

    let sizes =
        children |> List.map (fun child ->
            match child with
            | Expanded _ -> { Width = 0.0f; Height = 0.0f }
            | _ ->
                let s = measure child c
                if isRow then usedMain <- usedMain + s.Width; maxCross <- max maxCross s.Height
                else usedMain <- usedMain + s.Height; maxCross <- max maxCross s.Width
                s)

    // Remaining space for expanded
    let remaining = (if isRow then c.MaxW else c.MaxH) - usedMain
    if expandedTotal > 0 && remaining > 0.0f then
        usedMain <- usedMain + remaining

    if isRow then { Width = usedMain; Height = maxCross }
    else { Width = maxCross; Height = usedMain }

// =============================================================================
// Layout Pass
// =============================================================================

let rec layout (widget: Widget) (bounds: Rect) : LayoutNode =
    match widget with
    | Empty ->
        { Widget = widget; Bounds = bounds; Children = []; OnClick = None; OnHover = None }

    | Text _ ->
        { Widget = widget; Bounds = bounds; Children = []; OnClick = None; OnHover = None }

    | Image _ ->
        { Widget = widget; Bounds = bounds; Children = []; OnClick = None; OnHover = None }

    | Box(_, _, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None }

    | Padding(insets, child) ->
        let inner = {
            X = bounds.X + insets.Left; Y = bounds.Y + insets.Top
            Width = bounds.Width - insets.Left - insets.Right
            Height = bounds.Height - insets.Top - insets.Bottom
        }
        let childNode = layout child inner
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None }

    | Center(child) ->
        let s = measure child (Constraints.loose bounds.Width bounds.Height)
        let inner = {
            X = bounds.X + (bounds.Width - s.Width) / 2.0f
            Y = bounds.Y + (bounds.Height - s.Height) / 2.0f
            Width = s.Width; Height = s.Height
        }
        let childNode = layout child inner
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None }

    | SizedBox(_, _, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None }

    | Expanded(_, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None }

    | Row(mainAlign, crossAlign, spacing, children) ->
        layoutStack true mainAlign crossAlign spacing children bounds

    | Column(mainAlign, crossAlign, spacing, children) ->
        layoutStack false mainAlign crossAlign spacing children bounds

    | Clickable(onClick, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = Some onClick; OnHover = None }

    | Hoverable(onHover, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = Some onHover }

    | Dynamic(builder) ->
        layout (builder()) bounds

and layoutStack isRow mainAlign crossAlign spacing children bounds : LayoutNode =
    let c = Constraints.loose bounds.Width bounds.Height
    let n = children.Length
    let totalSpacing = if n > 1 then spacing * float32 (n - 1) else 0.0f

    // Measure and collect info
    let expandedList = children |> List.mapi (fun i child ->
        match child with Expanded(f, _) -> Some(i, f) | _ -> None) |> List.choose id
    let totalFlex = expandedList |> List.sumBy snd

    // First pass: measure non-expanded
    let mutable usedMain = 0.0f
    let sizes =
        children
        |> List.map (fun child ->
            match child with
            | Expanded _ -> { Width = 0.0f; Height = 0.0f }
            | _ ->
                let s = measure child c
                usedMain <- usedMain + (if isRow then s.Width else s.Height)
                s)
        |> Array.ofList

    // Compute expanded sizes
    let remaining = (if isRow then bounds.Width else bounds.Height) - usedMain - totalSpacing
    for (i, flex) in expandedList do
        let expandedSize = if totalFlex > 0 then remaining * float32 flex / float32 totalFlex else 0.0f
        sizes.[i] <- if isRow then { Width = expandedSize; Height = bounds.Height }
                     else { Width = bounds.Width; Height = expandedSize }

    // Total size
    let totalMain = (sizes |> Array.sumBy (fun s -> if isRow then s.Width else s.Height)) + totalSpacing

    // Starting position based on main alignment
    let mutable pos =
        match mainAlign with
        | MStart -> 0.0f
        | MCenter -> ((if isRow then bounds.Width else bounds.Height) - totalMain) / 2.0f
        | MEnd -> (if isRow then bounds.Width else bounds.Height) - totalMain
        | MSpaceBetween -> 0.0f

    // Layout each child
    let childNodes = children |> List.mapi (fun i child ->
        let size = sizes.[i]
        let crossPos =
            match crossAlign with
            | CStart -> 0.0f
            | CCenter -> if isRow then (bounds.Height - size.Height) / 2.0f else (bounds.Width - size.Width) / 2.0f
            | CEnd -> if isRow then bounds.Height - size.Height else bounds.Width - size.Width
            | CStretch -> 0.0f

        let childBounds =
            if isRow then
                { X = bounds.X + pos; Y = bounds.Y + crossPos
                  Width = size.Width
                  Height = if crossAlign = CStretch then bounds.Height else size.Height }
            else
                { X = bounds.X + crossPos; Y = bounds.Y + pos
                  Width = if crossAlign = CStretch then bounds.Width else size.Width
                  Height = size.Height }

        pos <- pos + (if isRow then size.Width else size.Height) + spacing
        layout child childBounds)

    { Widget = Row(mainAlign, crossAlign, spacing, children); Bounds = bounds; Children = childNodes; OnClick = None; OnHover = None }

// =============================================================================
// Paint Pass
// =============================================================================

let rec paint (ctx: DrawContext) (node: LayoutNode) =
    match node.Widget with
    | Empty -> ()

    | Text(content, fontSize, color, _bold) ->
        let font = ensureFont()
        let asc = float32 (abs (Text.ascender font (float fontSize)))
        let x = float node.Bounds.X
        let y = float (node.Bounds.Y + asc)
        ctx.SetFill(Solid color)
        ctx.SetFont(font, float fontSize)
        ctx.FillText(x, y, content)

    | Image(buffer) ->
        if buffer.Data <> 0n && buffer.Width > 0 && buffer.Height > 0 then
            let fb = Framebuffer.fromNative buffer.Data buffer.Width buffer.Height
            ctx.Emit(Blit(fb, vec2 (float node.Bounds.X) (float node.Bounds.Y), 1.0))

    | Box(color, radius, _) ->
        let r = rendererRect (float node.Bounds.X) (float node.Bounds.Y) (float node.Bounds.Width) (float node.Bounds.Height)
        if radius > 0.0f then
            ctx.Emit(FillRoundedRect(r, float radius * 1.0<px>, color))
        else
            ctx.Emit(FillRect(r, color))
        for child in node.Children do paint ctx child

    | _ ->
        for child in node.Children do paint ctx child

// =============================================================================
// Hit Testing
// =============================================================================

let rec hitTest (node: LayoutNode) x y : ((unit -> unit) option * (bool -> unit) option) =
    if not (Rect.contains node.Bounds x y) then (None, None)
    else
        // Check children (reverse for z-order)
        let mutable click = node.OnClick
        let mutable hover = node.OnHover
        for child in node.Children |> List.rev do
            let (c, h) = hitTest child x y
            if c.IsSome then click <- c
            if h.IsSome then hover <- h
        (click, hover)
