/// System-tray state: the StatusNotifierItem entries the panel renders. The
/// session's StatusNotifierWatcher/Host fills this in (querying each item's
/// icon/title over D-Bus); the panel draws the icons and routes clicks back
/// through `onActivate`.
module Composit.Applets.Tray

open Rbt.Renderer
open Wisp.Reactive

type TrayItem =
    { Service: string
      Id: string
      Title: string
      Icon: Framebuffer option
      Status: string }

let items = refSignal ([]: TrayItem list)

/// Activate an item (left click) — service id → the session calls its Activate.
let mutable onActivate: string -> unit = ignore

/// Build a Framebuffer from a StatusNotifierItem IconPixmap: ARGB32 in network
/// (big-endian) byte order, i.e. bytes [A,R,G,B] per pixel.
let iconFromArgb (w: int) (h: int) (bytes: byte[]) : Framebuffer option =
    if w <= 0 || h <= 0 || bytes.Length < w * h * 4 then None
    else
        let fb = Framebuffer.create w h (Color.rgba 0uy 0uy 0uy 0uy)
        let px = fb.Px.Span
        for i in 0 .. w * h - 1 do
            let p = i * 4
            px.[i] <- Pixel.fromColorPremul (Color.rgba bytes.[p + 1] bytes.[p + 2] bytes.[p + 3] bytes.[p])
        Some fb

/// Replace the tray contents from the watcher's raw data (Core builds the icons).
let update (raw: (string * string * string * string * (int * int * byte[]) option) list) =
    items.Value <-
        raw |> List.map (fun (service, id, title, status, pixmap) ->
            { Service = service; Id = id; Title = title; Status = status
              Icon = pixmap |> Option.bind (fun (w, h, b) -> iconFromArgb w h b) })
