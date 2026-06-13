/// Themed applet toolkit — a thin wrapper over ../widgets that styles controls
/// in the compositor's NATIVE chrome (3D-beveled, square, theme-colored) rather
/// than the default web/material flavor of Composit.Ui.Widgets, which clashes
/// with wm2/Motif/BeOS. Applets (panel, notifications, settings, menus) build on
/// this so they match the window decorations. Everything reads live colors from
/// Composit.Shell.Theme, so applets re-skin automatically when the theme changes.
module Composit.Applets.Toolkit

open Renderer
open Composit.Ui.Widget
open Composit.Ui.Reactive

module Theme = Composit.Shell.Theme

/// The active compositor theme.
let theme () : Theme.Theme = Theme.currentUiTheme ()

// ---------------------------------------------------------------------------
// Bevels — the defining native look: a 1px light edge top/left and dark edge
// bottom/right (raised), inverted for sunken/pressed. Drawn as a Canvas overlay
// inside a Stack, so it paints at the parent's full laid-out size.
// ---------------------------------------------------------------------------

let private bevelEdges (raised: bool) (t: Theme.Theme) (w: float) (h: float) : Cmd list =
    let hi = if raised then t.Highlight else t.Shadow
    let lo = if raised then t.Shadow else t.Highlight
    [ FillRect(rect 0.0 0.0 w 1.0, hi)            // top
      FillRect(rect 0.0 0.0 1.0 h, hi)            // left
      FillRect(rect 0.0 (h - 1.0) w 1.0, lo)      // bottom
      FillRect(rect (w - 1.0) 0.0 1.0 h, lo) ]    // right

/// A framed box: `fill` background with a raised/sunken native edge. Square
/// themes (ButtonRadius = 0) get the 2-tone bevel; rounded themes get a soft
/// 1px border so corners stay clean.
let frame (raised: bool) (fill: Color) (child: Widget) : Widget =
    let t = theme ()
    let r = float t.ButtonRadius
    if r > 0.0 then
        let edge = if raised then t.MidHighlight else t.MidShadow
        rounded r fill (border edge 1.0 r child)
    else
        stack [ box fill child
                canvas 0.0 0.0 (fun w h -> bevelEdges raised t w h) ]

// ---------------------------------------------------------------------------
// Surfaces
// ---------------------------------------------------------------------------

/// A vertical stack whose children stretch to full width (so separators / rows
/// fill the panel). The default applet container.
let vstack (spacing: float) (children: Widget list) : Widget =
    columnAlign MStart CStretch spacing children

let hstack (spacing: float) (children: Widget list) : Widget =
    rowSpaced spacing children

/// Window/applet content background (raised panel).
let panel (child: Widget) : Widget =
    let t = theme ()
    frame true t.PanelBg (pad 10.0 child)

/// An inset content group (sunken).
let group (child: Widget) : Widget =
    let t = theme ()
    frame false t.SurfaceColor (pad 8.0 child)

// ---------------------------------------------------------------------------
// Text
// ---------------------------------------------------------------------------

let heading (s: string) : Widget = textBoldStyled 15.0 (theme ()).TextColor s
let label (s: string) : Widget = textStyled 13.0 (theme ()).TextColor s
let labelBold (s: string) : Widget = textBoldStyled 13.0 (theme ()).TextColor s
let dim (s: string) : Widget = textStyled 13.0 (theme ()).TextDimColor s
let caption (s: string) : Widget = textStyled 11.0 (theme ()).TextDimColor s
let sectionLabel (s: string) : Widget =
    textBoldStyled 10.0 (theme ()).TextDimColor (s.ToUpperInvariant())

// ---------------------------------------------------------------------------
// Separator (engraved line: 1px shadow over 1px highlight)
// ---------------------------------------------------------------------------

let separator : Widget =
    let t = theme ()
    canvas 0.0 2.0 (fun w _ ->
        [ FillRect(rect 0.0 0.0 w 1.0, t.MidShadow)
          FillRect(rect 0.0 1.0 w 1.0, t.MidHighlight) ])

// ---------------------------------------------------------------------------
// Buttons — beveled, with persistent per-key hover state.
// ---------------------------------------------------------------------------

let private hoverCache = System.Collections.Generic.Dictionary<string, Signal<bool>>()
let private hoverSig (key: string) : Signal<bool> =
    match hoverCache.TryGetValue key with
    | true, s -> s
    | _ ->
        let s = signal false
        hoverCache.[key] <- s
        s

/// Black or white, whichever reads on `c` (perceptual luminance).
let contrastText (c: Color) : Color =
    let lum = 0.299 * float c.R + 0.587 * float c.G + 0.114 * float c.B
    if lum > 140.0 then Color.black else Color.white

let private buttonWith (key: string) (baseFill: Theme.Theme -> Color) (hoverFill: Theme.Theme -> Color)
                       (content: Widget) (onClick: unit -> unit) : Widget =
    let hov = hoverSig key
    dynamic (fun () ->
        let t = theme ()
        let f = if hov.Value then hoverFill t else baseFill t
        hoverable (fun h -> hov.Value <- h)
            (clickable onClick (frame true f (padXY 12.0 5.0 content))))

/// Standard push button.
let button (label: string) (onClick: unit -> unit) : Widget =
    buttonWith ("btn:" + label) (fun t -> t.ControlBg) (fun t -> t.SurfaceLight)
        (textStyled 13.0 (theme ()).TextColor label) onClick

/// Accent / default button (primary action). Text contrasts the accent fill so
/// it stays readable even when the theme's PrimaryColor == its title text (wm2).
let buttonAccent (label: string) (onClick: unit -> unit) : Widget =
    let fg = contrastText (theme ()).PrimaryColor
    buttonWith ("btnA:" + label) (fun t -> t.PrimaryColor) (fun t -> t.PrimaryHover)
        (textBoldStyled 13.0 fg label) onClick

/// A bare icon/label button for panels (no heavy frame until hovered).
let toolButton (key: string) (content: Widget) (onClick: unit -> unit) : Widget =
    let hov = hoverSig ("tool:" + key)
    dynamic (fun () ->
        let t = theme ()
        let inner = padXY 8.0 4.0 content
        hoverable (fun h -> hov.Value <- h)
            (clickable onClick
                (if hov.Value then frame true t.SurfaceLight inner else box t.PanelBg inner)))

// ---------------------------------------------------------------------------
// Rows / list items / menu items
// ---------------------------------------------------------------------------

/// A label/value row (e.g. settings line "Wi-Fi   connected").
let infoRow (title: string) (value: string) : Widget =
    padXY 2.0 4.0 (rowAlign MSpaceBetween CCenter 0.0 [ label title; dim value ])

/// A clickable menu/list item (generic content) with hover highlight.
let menuItem (key: string) (content: Widget) (onClick: unit -> unit) : Widget =
    let hov = hoverSig ("mi:" + key)
    dynamic (fun () ->
        let t = theme ()
        let bg = if hov.Value then t.PrimaryColor else t.PanelBg
        hoverable (fun h -> hov.Value <- h)
            (clickable onClick (box bg (padXY 10.0 5.0 content))))

/// A clickable text menu item (text recolors on hover).
let textItem (text: string) (onClick: unit -> unit) : Widget =
    let key = "ti:" + text
    let hov = hoverSig key
    dynamic (fun () ->
        let t = theme ()
        let bg = if hov.Value then t.PrimaryColor else t.PanelBg
        let fg = if hov.Value then t.ActiveTitleText else t.TextColor
        hoverable (fun h -> hov.Value <- h)
            (clickable onClick
                (box bg (padXY 10.0 5.0 (textStyled 13.0 fg text)))))

// ---------------------------------------------------------------------------
// Indicators
// ---------------------------------------------------------------------------

/// A small sunken checkbox; filled with the accent color when on.
let checkbox (on: bool) : Widget =
    let t = theme ()
    let inner =
        if on then box t.PrimaryColor (sized 14.0 14.0 empty)
        else sized 14.0 14.0 empty
    frame false t.DocumentBg inner

/// A labelled toggle row.
let toggleRow (text: string) (on: bool) : Widget =
    padXY 2.0 4.0 (rowAlign MSpaceBetween CCenter 0.0 [ label text; checkbox on ])

// ---------------------------------------------------------------------------
// Panel
// ---------------------------------------------------------------------------

/// A themed top panel bar: PanelBg fill with an engraved bottom edge, `left`
/// items pushed to the left and `right` items to the right.
let panelBar (height: float) (left: Widget list) (right: Widget list) : Widget =
    let t = theme ()
    stack [
        box t.PanelBg
            (sizedH height
                (padXY 6.0 0.0
                    (rowAlign MSpaceBetween CCenter 6.0
                        [ rowSpaced 6.0 left; rowSpaced 6.0 right ])))
        canvas 0.0 0.0 (fun w h ->
            [ FillRect(rect 0.0 (h - 2.0) w 1.0, t.MidShadow)
              FillRect(rect 0.0 (h - 1.0) w 1.0, t.MidHighlight) ]) ]

/// A taskbar entry — sunken/pressed when the window is focused, raised otherwise.
let taskButton (key: string) (title: string) (active: bool) (onClick: unit -> unit) : Widget =
    let hov = hoverSig ("task:" + key)
    let shown = if title.Length > 18 then title.Substring(0, 16) + "…" else title
    dynamic (fun () ->
        let t = theme ()
        let fill = if active then t.SurfaceLight elif hov.Value then t.ControlBg else t.PanelBg
        hoverable (fun h -> hov.Value <- h)
            (clickable onClick
                (frame (not active) fill (padXY 10.0 4.0 (textStyled 12.0 t.TextColor shown)))))
