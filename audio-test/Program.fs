module AudioTest

open Composit.AudioCapture

[<EntryPoint>]
let main _ =
    let lockObj = obj ()
    let mutable frames = 0
    let mutable bytes = 0
    if start (fun f -> lock lockObj (fun () -> frames <- frames + 1; bytes <- bytes + f.Length)) then
        System.Threading.Thread.Sleep 1500
        stop ()
        let kbps = float bytes * 8.0 / 1500.0
        printfn "[audio-test] %d Opus frames, %d bytes (~%.0f kbps)" frames bytes kbps
        if frames > 30 then (printfn "[audio-test] capture+encode WORKS"; 0)
        else (printfn "[audio-test] too few frames"; 1)
    else 1
