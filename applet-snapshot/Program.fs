module AppletSnapshot

open System
open System.IO
open Renderer
open Composit.Ui.Widget
open Composit.Applets
module Theme = Composit.Shell.Theme

// Minimal PNG writer (RGBA, no deps) — same approach as widgets/snapshot.
module Png =
    let private crcTable =
        [| for i in 0u .. 255u ->
            let mutable c = i
            for _ in 0..7 do c <- (if c &&& 1u <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1)
            c |]
    let private crc (d: byte[]) =
        let mutable c = 0xFFFFFFFFu
        for b in d do c <- crcTable.[int ((c ^^^ uint32 b) &&& 0xFFu)] ^^^ (c >>> 8)
        c ^^^ 0xFFFFFFFFu
    let private be (v: uint32) = [| byte (v>>>24); byte (v>>>16); byte (v>>>8); byte v |]
    let private chunk (s: Stream) (ty: byte[]) (d: byte[]) =
        s.Write(be (uint32 d.Length)); s.Write ty; s.Write d; s.Write(be (crc (Array.append ty d)))
    let save (path: string) (w: int) (h: int) (px: Memory<uint32>) =
        let sp = px.Span
        use fs = File.Create path
        fs.Write [| 0x89uy;0x50uy;0x4Euy;0x47uy;0x0Duy;0x0Auy;0x1Auy;0x0Auy |]
        chunk fs "IHDR"B (Array.concat [ be (uint32 w); be (uint32 h); [|8uy;6uy;0uy;0uy;0uy|] ])
        use raw = new MemoryStream()
        for y in 0..h-1 do
            raw.WriteByte 0uy
            for x in 0..w-1 do
                let p = sp.[y*w+x]
                raw.WriteByte(byte ((p>>>16)&&&0xFFu)); raw.WriteByte(byte ((p>>>8)&&&0xFFu))
                raw.WriteByte(byte (p&&&0xFFu)); raw.WriteByte(byte ((p>>>24)&&&0xFFu))
        let rb = raw.ToArray()
        let mutable a1 = 1u
        let mutable a2 = 0u
        for b in rb do a1 <- (a1 + uint32 b) % 65521u; a2 <- (a2 + a1) % 65521u
        use comp = new MemoryStream()
        comp.WriteByte 0x78uy; comp.WriteByte 0x01uy
        use ds = new System.IO.Compression.DeflateStream(comp, System.IO.Compression.CompressionMode.Compress, true)
        ds.Write rb; ds.Close()
        comp.Write(be ((a2 <<< 16) ||| a1))
        chunk fs "IDAT"B (comp.ToArray())
        chunk fs "IEND"B [||]

/// A demo applet showing the themed primitives.
let demo () : Widget =
    Toolkit.panel (
        Toolkit.vstack 8.0 [
            Toolkit.heading "Composit Settings"
            Toolkit.caption "themed applet toolkit"
            Toolkit.separator
            Toolkit.sectionLabel "Network"
            Toolkit.infoRow "Wi-Fi" "MagicDoor — connected"
            Toolkit.infoRow "Ethernet" "unplugged"
            Toolkit.separator
            Toolkit.sectionLabel "Preferences"
            Toolkit.toggleRow "Dark mode" true
            Toolkit.toggleRow "Notifications" true
            Toolkit.toggleRow "Auto-suspend" false
            Toolkit.separator
            Toolkit.hstack 8.0 [
                Toolkit.button "Cancel" ignore
                Toolkit.button "Apply" ignore
                Toolkit.buttonAccent "OK" ignore
            ]
        ])

[<EntryPoint>]
let main argv =
    let themeName = if argv.Length > 0 then argv.[0] else "wm2"
    match Theme.themeByName themeName with
    | Some t -> Theme.setTheme t
    | None -> printfn "unknown theme '%s', using default" themeName

    let fontPath =
        [ "../../renderer/NotoSans-Regular.ttf"
          "/home/shelly/Dev/renderer/NotoSans-Regular.ttf" ]
        |> List.tryFind File.Exists
        |> Option.defaultValue "/home/shelly/Dev/renderer/NotoSans-Regular.ttf"
    Composit.Ui.Layout.initFont fontPath

    let menuMode = argv |> Array.contains "menu"
    let notifMode = argv |> Array.contains "notif"
    let quickMode = argv |> Array.contains "quick"
    let settingsMode = argv |> Array.contains "settings"
    let authMode = argv |> Array.contains "auth"
    let w, h =
        if menuMode then 280, 470
        elif notifMode then 360, 420
        elif quickMode then 330, 420
        elif settingsMode then 440, 320
        elif authMode then 480, 280
        else 360, 380
    Composit.Ui.Layout.initOverlayBounds { X = 0.0; Y = 0.0; Width = float w; Height = float h }
    let backend = Raster.create ()
    let bg = (Toolkit.theme ()).DesktopColor
    let content =
        if menuMode then
            Toolkit.frame true (Toolkit.theme ()).PanelBg
                (pad 6.0 (sizedW 252.0 (Composit.Shell.Apps.DesktopPanel.appMenuContent ())))
        elif notifMode then
            Toasts.push "Slack" "New message from Anna" "Are we still on for 3pm?"
            Toasts.push "Calendar" "Standup in 5 minutes" ""
            Toasts.push "Updates" "12 packages can be upgraded" "Open the software updater to apply."
            Toolkit.frame true (Toolkit.theme ()).PanelBg
                (pad 6.0 (sizedW 340.0 (Toasts.centerView ())))
        elif quickMode then
            (try Composit.Applets.Volume.refresh () with _ -> ())
            Composit.Shell.Apps.DesktopPanel.quickContent ()
        elif settingsMode then
            // optional trailing tab index, e.g. "settings 1" for the Sound pane
            (argv |> Array.tryItem (Array.findIndex ((=) "settings") argv + 1)
             |> Option.bind (fun s -> match System.Int32.TryParse s with true, n -> Some n | _ -> None)
             |> Option.iter Composit.Shell.Apps.SystemSettings.setTab)
            (try Composit.Applets.Volume.refresh () with _ -> ())
            Toolkit.frame true (Toolkit.theme ()).PanelBg (pad 8.0 (Composit.Shell.Apps.SystemSettings.view ()))
        elif authMode then
            Composit.Applets.AuthPrompt.show "An application is attempting to perform an action that requires privileges." ignore
            for kc in [ 35u; 23u; 31u ] do Composit.Applets.AuthPrompt.feedKey kc   // type 3 chars → dots
            Composit.Applets.AuthPrompt.view ()
        else demo ()
    let widget = Toolkit.frame false (Toolkit.theme ()).DesktopColor (pad 14.0 content)
    let fb = Composit.Ui.Render.renderWithBg bg backend w h widget
    let suffix = if menuMode then "-menu" elif notifMode then "-notif" elif quickMode then "-quick" elif settingsMode then "-settings" else ""
    let outPath = sprintf "/tmp/toolkit-%s%s.png" themeName suffix
    Png.save outPath fb.W fb.H fb.Px
    printfn "wrote %s (%dx%d)" outPath fb.W fb.H
    0
