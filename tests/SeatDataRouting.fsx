open System
open System.Text
open Composit.Compositor
open Composit.Desktop

let equal expected actual =
    if expected <> actual then failwithf "expected %A, got %A" expected actual

let words (values: uint32 list) = values |> List.map BitConverter.GetBytes |> Array.concat
let mimeArg (value: string) =
    let text = Encoding.UTF8.GetBytes value
    let length = text.Length + 1
    let padded = Array.zeroCreate<byte> ((length + 3) &&& ~~~3)
    Array.Copy(text, padded, text.Length)
    Array.append (words [uint32 length]) padded

let request state client id op payload = dispatchMessage client state id op payload 0 None
let word (bytes: byte[]) offset = BitConverter.ToUInt32(bytes, offset)

let readEvents (client: Client) =
    let rec read offset acc =
        if offset = client.SendOffset then List.rev acc
        else
            let header = word client.SendBuffer (offset + 4)
            let length = int (header >>> 16)
            if length < 8 || offset + length > client.SendOffset then failwith "invalid event length"
            let body = client.SendBuffer.[offset + 8 .. offset + length - 1]
            read (offset + length) ((word client.SendBuffer offset, uint16 header, body) :: acc)
    let events = read 0 []
    client.SendOffset <- 0
    events

let selections events =
    events |> List.choose (function (device, 5us, body) -> Some (device, word body 0) | _ -> None)

let offeredSelection device events =
    let offer =
        events |> List.pick (function (id, 0us, body) when id = device -> Some (word body 0) | _ -> None)
    if offer = 0u then failwith "selection must introduce a non-null offer"
    equal (Some (device, offer)) (selections events |> List.tryFind (fun (id, _) -> id = device))
    offer

let clipboard = CompositorState.create ()
DataExchange.register clipboard
let first = createClient 10
let second = createClient 11
clipboard.Clients <- [first; second]

let registerDataClient client =
    client.Objects <- client.Objects.Add(2u, SeatObj { Id = 2u; Version = 5u }).Add(3u, DataDeviceManager 3u)
    Handlers.compositorCreateSurface client clipboard 0u (words [4u]) 0
    match client.Objects.[4u] with
    | Surface surface -> surface
    | _ -> failwith "missing wl_surface"

let firstSurface = registerDataClient first
let secondSurface = registerDataClient second
clipboard.FocusedSurface <- Some firstSurface
request clipboard first 3u 1us (words [5u; 2u])
request clipboard first 3u 1us (words [6u; 2u])
request clipboard second 3u 1us (words [5u; 2u])
equal [(5u, 0u); (6u, 0u)] (readEvents first |> selections)
equal [] (readEvents second |> selections)

request clipboard first 3u 0us (words [7u])
request clipboard first 7u 0us (mimeArg "application/octet-stream")
request clipboard first 5u 1us (words [7u; 1u])
let clipboardEvents = readEvents first
let firstOffer = offeredSelection 5u clipboardEvents
let secondOffer = offeredSelection 6u clipboardEvents
if firstOffer = secondOffer then failwith "each data device needs its own offer"
equal [] (readEvents second |> selections)

request clipboard first 5u 1us (words [0u; 2u])
equal [(5u, 0u); (6u, 0u)] (readEvents first |> selections)
equal [] (readEvents second |> selections)

request clipboard first 5u 1us (words [7u; 3u])
readEvents first |> ignore
request clipboard first 7u 1us [||]
equal [(5u, 0u); (6u, 0u)] (readEvents first |> selections)

clipboard.FocusedSurface <- Some secondSurface
DataExchange.setExternalClipboard clipboard "imported text"
let externalEvents = readEvents second
let externalOffer = offeredSelection 5u externalEvents
let externalMimes =
    externalEvents |> List.choose (function
        | id, 0us, body when id = externalOffer -> Some (Encoding.UTF8.GetString(body, 4, int (word body 0) - 1))
        | _ -> None)
if not (List.contains "text/plain;charset=utf-8" externalMimes) then failwith "imported text must be pasteable"
equal [] (readEvents first |> selections)

// A device bound after keyboard focus already exists also gets the active selection.
request clipboard second 3u 1us (words [6u; 2u])
let lateOffer = offeredSelection 6u (readEvents second)
if lateOffer = externalOffer then failwith "late data device reused a different device's offer"

let seat = CompositorState.create ()
let inputClient = createClient 20
inputClient.Objects <- inputClient.Objects.Add(2u, SeatObj { Id = 2u; Version = 5u }).Add(3u, RelativePointerManager)
request seat inputClient 2u 0us (words [4u])
request seat inputClient 3u 1us (words [5u; 4u])
request seat inputClient 3u 1us (words [6u; 4u])
request seat inputClient 5u 0us [||]
readEvents inputClient |> ignore
sendRelativePointerMotion inputClient 17u 1.5 (-2.0)
match readEvents inputClient with
| [(6u, 0us, body)] ->
    equal 17000u (word body 4)
    equal 384 (BitConverter.ToInt32(body, 8))
    equal (-512) (BitConverter.ToInt32(body, 12))
| events -> failwithf "expected motion on only the live relative pointer, got %A" events

request seat inputClient 4u 1us [||]
readEvents inputClient |> ignore
sendRelativePointerMotion inputClient 18u 1.0 1.0
equal [] (readEvents inputClient)

printfn "Seat and clipboard routing regressions passed"
