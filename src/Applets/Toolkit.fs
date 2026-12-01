/// Shell-specific styling for retained Wisp elements. Native chrome uses the
/// same palette as window decorations, including wm2's square edges.
module Composit.Applets.Toolkit

open Rbt.Renderer
open Wisp.Layout
open Wisp.Reactive
open System.Globalization

module Theme = Composit.Shell.Theme

let theme () = Theme.currentUiTheme ()

let mutable private shellFont: Text.FontData option = None
let initFont path = shellFont <- Some (Font.load path)

let private fontFor bold =
    match shellFont with
    | Some f -> f
    | None -> if bold then Font.bold () else Font.regular ()

let private clipRect x y w h cmds =
    let x1, y1 = x + w, y + h
    [ Cmd.Clip(
          [ MoveTo(vec2 x y); LineTo(vec2 x1 y); LineTo(vec2 x1 y1); LineTo(vec2 x y1); Close ],
          NonZero, cmds) ]

let private advance glyphs =
    glyphs |> List.sumBy (fun (run: Text.GlyphRun) -> run.Glyphs |> Array.sumBy (fun g -> g.XAdv))

let private textWithColor size bold showTail (color: unit -> Color) (read: unit -> string) =
    let font = fontFor bold
    let ascent = Text.ascender font size
    let height = ascent - Text.descender font size
    let e = Element()
    let mutable content = null
    let mutable glyphs = []
    let mutable width = 0.0
    e.LayoutFn <- fun e c -> e.Size <- BoxConstraints.constrain c { W = width; H = height }
    e.PaintFn <- fun e x y ->
        let w, h = e.Size.W, e.Size.H
        if w <= 0.0 || h <= 0.0 || List.isEmpty glyphs then []
        else
            let origin = if showTail then x + min 0.0 (w - width) else x
            let run = [ DrawGlyphs(vec2 origin (y + ascent), glyphs, Solid(color ())) ]
            if width > w || height > h then clipRect x y w h run else run
    effect (fun () ->
        let next = read ()
        if next <> content then
            content <- next
            glyphs <- Text.layout font size next
            width <- advance glyphs
            markNeedsLayout e)
    |> ignore
    e

let textf size color bold read = textWithColor size bold false (fun () -> color) read
let text size color content = textf size color false (fun () -> content)
let textBold size color content = textf size color true (fun () -> content)
let textBoldf size color read = textf size color true read

/// Retained paragraphs wrap at word boundaries and at grapheme boundaries
/// when a single token is wider than the available line.
let private wrappedTextf size color bold (read: unit -> string) =
    let font = fontFor bold
    let ascent = Text.ascender font size
    let lineHeight = ascent - Text.descender font size
    let shape s = let glyphs = Text.layout font size s in glyphs, advance glyphs
    let e = Element()
    let mutable content = ""
    let mutable maxWidth = -1.0
    let rows = ResizeArray<Text.GlyphRun list>()
    let mutable textWidth = 0.0
    let wrap width =
        rows.Clear()
        textWidth <- 0.0
        for hardLine in content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n') do
            let add (glyphs, w) =
                rows.Add glyphs
                textWidth <- max textWidth w
            let mutable current = ""
            let mutable shaped = [], 0.0
            for word in hardLine.Split(' ', System.StringSplitOptions.RemoveEmptyEntries) do
                let trial = if current = "" then word else current + " " + word
                let candidate = shape trial
                if snd candidate <= width then
                    current <- trial
                    shaped <- candidate
                else
                    if current <> "" then add shaped
                    let wordShape = if current = "" then candidate else shape word
                    current <- word
                    shaped <- wordShape
                    if snd wordShape > width && width > 0.0 then
                        current <- ""
                        shaped <- [], 0.0
                        let graphemes = StringInfo.GetTextElementEnumerator word
                        while graphemes.MoveNext() do
                            let unitText = graphemes.GetTextElement()
                            let combined = current + unitText
                            let combinedShape = shape combined
                            if current <> "" && snd combinedShape > width then
                                add shaped
                                current <- unitText
                                shaped <- shape unitText
                            else
                                current <- combined
                                shaped <- combinedShape
            add shaped
    e.LayoutFn <- fun e c ->
        if c.MaxW <> maxWidth then
            maxWidth <- c.MaxW
            wrap maxWidth
        e.Size <- BoxConstraints.constrain c { W = textWidth; H = lineHeight * float rows.Count }
    e.PaintFn <- fun e x y ->
        let w, h = e.Size.W, e.Size.H
        if w <= 0.0 || h <= 0.0 then []
        else
            let count = min rows.Count (int (ceil (h / lineHeight)))
            let cmds =
                [ for i in 0 .. count - 1 do
                    if not (List.isEmpty rows.[i]) then
                        yield DrawGlyphs(vec2 x (y + ascent + float i * lineHeight), rows.[i], Solid color) ]
            if textWidth > w || lineHeight * float rows.Count > h then clipRect x y w h cmds else cmds
    effect (fun () ->
        let next = read ()
        if next <> content then
            content <- next
            maxWidth <- -1.0
            markNeedsLayout e)
    |> ignore
    e

let vstack gap children = columnA MStart CStretch gap children
let hstack gap children = rowA MStart CCenter gap children

let private wrap (child: Element) layout paint =
    let e = Element()
    e.Children.Add child
    child.Parent <- Some e
    e.LayoutFn <- fun e c -> child.Layout(layout c); e.Size <- child.Size
    e.PaintFn <- paint
    e

/// Keep a popup within the available output, even on a small display.
let width w (child: Element) =
    wrap child
        (fun c -> let w = max c.MinW (min c.MaxW w) in { c with MinW = w; MaxW = w })
        (fun _ x y -> child.Paint(x, y))

let private style (before: float -> float -> float -> float -> Cmd list)
                  (after: float -> float -> float -> float -> Cmd list) (child: Element) =
    wrap child id (fun e x y ->
        before x y e.Size.W e.Size.H @ child.Paint(x, y) @ after x y e.Size.W e.Size.H)

let private noPaint _ _ _ _ = []

let private face (t: Theme.Theme) fill x y w h =
    let r = float t.ButtonRadius
    if r > 0.0 then [ FillRoundedRect(rect x y w h, r * 1.0<px>, fill) ]
    else [ FillRect(rect x y w h, fill) ]

let private frameEdge (t: Theme.Theme) raised x y w h =
    if w < 1.0 || h < 1.0 then []
    elif t.ButtonRadius > 0.0f then
        let edge = if raised then t.MidHighlight else t.MidShadow
        let stroke =
            { Width = 1.0<px>; Cap = Butt; Join = Miter; Paint = Solid edge
              DashArray = []; DashOffset = 0.0<px>; MiterLimit = 4.0 }
        [ StrokeRoundedRect(rect (x + 0.5) (y + 0.5) (w - 1.0) (h - 1.0), float t.ButtonRadius * 1.0<px>, stroke) ]
    else
        let hi, lo = if raised then t.Highlight, t.Shadow else t.Shadow, t.Highlight
        [ FillRect(rect x y w 1.0, hi)
          FillRect(rect x y 1.0 h, hi)
          FillRect(rect x (y + h - 1.0) w 1.0, lo)
          FillRect(rect (x + w - 1.0) y 1.0 h, lo) ]

let frame raised fill child =
    let t = theme ()
    style (face t fill) (frameEdge t raised) child

let panel child = frame true (theme ()).PanelBg (padding 10.0 child)
let group child = frame false (theme ()).SurfaceColor (padding 8.0 child)

let heading s = textBold 15.0 (theme ()).TextColor s
let headingf f = textBoldf 15.0 (theme ()).TextColor f
let label s = text 13.0 (theme ()).TextColor s
let labelf f = textf 13.0 (theme ()).TextColor false f
let fieldf f =
    let color = (theme ()).TextColor
    textWithColor 13.0 false true (fun () -> color) f
let labelBold s = textBold 13.0 (theme ()).TextColor s
let dim s = text 13.0 (theme ()).TextDimColor s
let dimf f = textf 13.0 (theme ()).TextDimColor false f
let caption s = text 11.0 (theme ()).TextDimColor s
let sectionLabel (s: string) = textBold 10.0 (theme ()).TextDimColor (s.ToUpperInvariant())
let paragraphf f = wrappedTextf 13.0 (theme ()).TextColor false f
let paragraphBold s = wrappedTextf 13.0 (theme ()).TextColor true (fun () -> s)
let paragraphDim s = wrappedTextf 13.0 (theme ()).TextDimColor false (fun () -> s)

let separator () =
    let t = theme ()
    heightBox 2.0
        (canvasFill (fun x y w _ ->
            [ FillRect(rect x y w 1.0, t.MidShadow)
              FillRect(rect x (y + 1.0) w 1.0, t.MidHighlight) ]))

let contrastText (c: Color) =
    let lum = 0.299 * float c.R + 0.587 * float c.G + 0.114 * float c.B
    if lum > 140.0 then Color.black else Color.white

/// Invalidate cached window pixels via the same Wisp scheduler as changed text.
let repaintWhen (read: unit -> 'a) (e: Element) =
    let mutable previous = ValueNone
    effect (fun () ->
        let current = read ()
        match previous with
        | ValueNone -> previous <- ValueSome current
        | ValueSome old when System.Collections.Generic.EqualityComparer<_>.Default.Equals(old, current) -> ()
        | ValueSome _ ->
            previous <- ValueSome current
            requestPaint e)
    |> ignore
    e

let private interactive (onClick: unit -> unit) make =
    let mutable hovered = false
    let e = clickable onClick (make (fun () -> hovered))
    e.OnHover <- Some(fun h ->
        if h <> hovered then
            hovered <- h
            requestPaint e)
    e

let private pushButton raised fill content onClick =
    let t = theme ()
    interactive onClick (fun hovered ->
        style
            (fun x y w h -> face t (fill (hovered ())) x y w h)
            (fun x y w h -> frameEdge t (raised ()) x y w h)
            content)

let buttonf content onClick =
    let t = theme ()
    pushButton (fun () -> true) (fun h -> if h then t.SurfaceLight else t.ControlBg)
        (padXY 12.0 5.0 (labelf content)) onClick

let button label onClick = buttonf (fun () -> label) onClick

let buttonAccentf content onClick =
    let t = theme ()
    pushButton (fun () -> true) (fun h -> if h then t.PrimaryHover else t.PrimaryColor)
        (padXY 12.0 5.0 (textf 13.0 (contrastText t.PrimaryColor) true content)) onClick

let buttonAccent label onClick = buttonAccentf (fun () -> label) onClick

let toolButton content onClick =
    let t = theme ()
    interactive onClick (fun hovered ->
        style
            (fun x y w h ->
                if hovered () then face t t.SurfaceLight x y w h
                else [ FillRect(rect x y w h, t.PanelBg) ])
            (fun x y w h -> if hovered () then frameEdge t true x y w h else [])
            (padXY 8.0 4.0 content))

let infoRowWith title value =
    padXY 2.0 4.0 (rowA MSpaceBetween CCenter 6.0 [ title; value ])

let infoRow title value = infoRowWith (label title) (dim value)
let infoRowf title value = infoRowWith (label title) (dimf value)

/// Native menu accent and contrast; the row and its handlers stay in place.
let menuItem (selected: unit -> bool) (name: string) onClick =
    let t = theme ()
    interactive onClick (fun hovered ->
        let label =
            textWithColor 13.0 false false
                (fun () -> if hovered () || selected () then contrastText t.PrimaryColor else t.TextColor)
                (fun () -> name)
        style
            (fun x y w h ->
                let bg = if hovered () || selected () then t.PrimaryColor else t.PanelBg
                [ FillRect(rect x y w h, bg) ])
            noPaint (padXY 10.0 5.0 label))
    |> repaintWhen selected

let textItem name onClick = menuItem (fun () -> false) name onClick

let toggleRowf name (isOn: unit -> bool) =
    let t = theme ()
    let check =
        canvas 14.0 14.0 (fun x y w h ->
            if isOn () then [ FillRect(rect (x + 2.0) (y + 2.0) (w - 4.0) (h - 4.0), t.PrimaryColor) ]
            else [])
        |> repaintWhen isOn
        |> frame false t.DocumentBg
    infoRowWith (label name) check

let toggleRow name isOn = toggleRowf name (fun () -> isOn)

let progress height (value: unit -> float) (color: unit -> Color) =
    let t = theme ()
    heightBox height
        (canvasFill (fun x y w h ->
            let filled = max 0.0 (w - 2.0) * System.Math.Clamp(value (), 0.0, 1.0)
            if filled > 0.0 && h > 2.0 then [ FillRect(rect (x + 1.0) (y + 1.0) filled (h - 2.0), color ()) ]
            else [])
         |> repaintWhen (fun () -> value (), color ())
         |> frame false t.DocumentBg)

let selectedButton (active: unit -> bool) content onClick =
    let t = theme ()
    pushButton (fun () -> not (active ()))
        (fun h -> if active () then t.SurfaceLight elif h then t.ControlBg else t.PanelBg)
        content onClick
    |> repaintWhen active

let taskButtonf (title: unit -> string) (active: unit -> bool) onClick =
    let t = theme ()
    let shown () =
        let s = title ()
        if s.Length > 18 then s.Substring(0, 16) + "…" else s
    selectedButton active (padXY 10.0 4.0 (textf 12.0 t.TextColor false shown)) onClick

let scroll state (child: Element) =
    let viewport = scrollView state child
    let limit () = max 0.0 (child.Size.H - viewport.Size.H)
    let place offset = child.Y <- -(min (limit ()) offset)
    let layout = viewport.LayoutFn
    viewport.LayoutFn <- fun e c ->
        layout e c
        place (state.Peek())
    viewport.OnScroll <- Some(fun dy ->
        let maxScroll = limit ()
        let current = min maxScroll (state.Peek())
        let next = System.Math.Clamp(current - dy, 0.0, maxScroll)
        if next <> current then state.Value <- next)
    viewport |> repaintWhen (fun () ->
        let offset = state.Value
        place offset
        offset)

let panelBar height left right =
    let t = theme ()
    let leading = hstack 6.0 left
    let leadingPaint = leading.PaintFn
    leading.PaintFn <- fun e x y ->
        if e.Size.W = 0.0 || e.Children.Count = 0 then []
        else
            let cmds = leadingPaint e x y
            let last = e.Children.[e.Children.Count - 1]
            if last.X + last.Size.W <= e.Size.W then cmds
            else clipRect x y e.Size.W e.Size.H cmds
    heightBox height
        (style
            (fun x y w h -> [ FillRect(rect x y w h, t.PanelBg) ])
            (fun x y w h ->
                [ FillRect(rect x (y + h - 2.0) w 1.0, t.MidShadow)
                  FillRect(rect x (y + h - 1.0) w 1.0, t.MidHighlight) ])
            (padXY 6.0 0.0 (hstack 6.0 [ expanded 1 leading; hstack 6.0 right ])))

