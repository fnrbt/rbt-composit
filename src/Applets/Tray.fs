/// System-tray state: the StatusNotifierItem entries the panel renders. The
/// session's StatusNotifierWatcher/Host fills this in (querying each item's
/// icon/title over D-Bus); the panel draws the icons and routes clicks back
/// through `onActivate`.
module Composit.Applets.Tray

open Renderer
open Composit.Ui.Reactive

type TrayItem =
    { Service: string
      Id: string
      Title: string
      Icon: Framebuffer option
      Status: string }

let mutable Items: TrayItem list = []
let revision = signal 0

/// Activate an item (left click) — service id → the session calls its Activate.
let mutable onActivate: string -> unit = ignore

/// Build a Framebuffer from a StatusNotifierItem IconPixmap: ARGB32 in network
/// (big-endian) byte order, i.e. bytes [A,R,G,B] per pixel.
let iconFromArgb (w: int) (h: int) (bytes: byte[]) : Framebuffer option =
    if w <= 0 || h <= 0 || bytes.Length < w * h * 4 then None
    else
        let fb = Framebuffer.create w h { R = 0uy; G = 0uy; B = 0uy; A = 0uy }
        let px = fb.Px.Span
        for i in 0 .. w * h - 1 do
            let a = uint32 bytes.[i * 4]
            let r = uint32 bytes.[i * 4 + 1]
            let g = uint32 bytes.[i * 4 + 2]
            let b = uint32 bytes.[i * 4 + 3]
            px.[i] <- (a <<< 24) ||| (r <<< 16) ||| (g <<< 8) ||| b
        Some fb

/// Replace the tray contents from the watcher's raw data (Core builds the icons).
let update (raw: (string * string * string * string * (int * int * byte[]) option) list) =
    Items <-
        raw |> List.map (fun (service, id, title, status, pixmap) ->
            { Service = service; Id = id; Title = title; Status = status
              Icon = pixmap |> Option.bind (fun (w, h, b) -> iconFromArgb w h b) })
    revision.Value <- revision.Value + 1
