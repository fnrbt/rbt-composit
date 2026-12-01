open System
open System.Runtime.InteropServices
open Composit.Compositor
open Composit.Desktop

[<DllImport("libc")>]
extern int close(int fd)

let equal expected actual =
    if expected <> actual then failwithf "expected %A, got %A" expected actual

let words (values: uint32 list) = values |> List.map BitConverter.GetBytes |> Array.concat

let takeEvents (client: Client) =
    let rec readEvents offset acc =
        if offset = client.SendOffset then List.rev acc
        else
            let objectId = BitConverter.ToUInt32(client.SendBuffer, offset)
            let header = BitConverter.ToUInt32(client.SendBuffer, offset + 4)
            let size = int (header >>> 16)
            if size < 8 || size % 4 <> 0 || offset + size > client.SendOffset then
                failwithf "malformed event at %d: %d bytes" offset size
            let payload = client.SendBuffer.[offset + 8 .. offset + size - 1]
            readEvents (offset + size) ((objectId, int (header &&& 0xffffu), payload) :: acc)
    let events = readEvents 0 []
    client.SendOffset <- 0
    events

let opcodes id events = [ for obj, opcode, _ in events do if obj = id then yield opcode ]
let payload id opcode events =
    events |> List.pick (fun (obj, op, body) -> if obj = id && op = opcode then Some body else None)
let uintAt (bytes: byte[]) offset = BitConverter.ToUInt32(bytes, offset)
let pairAt bytes offset = uintAt bytes offset, uintAt bytes (offset + 4)
let textAt (bytes: byte[]) offset =
    Text.Encoding.UTF8.GetString(bytes, offset + 4, int (uintAt bytes offset) - 1)

let state = CompositorState.create ()
OutputManagement.register state
state.ScreenWidth <- 1024
state.ScreenHeight <- 768

let request client objectId opcode args = dispatchMessage client state objectId opcode args 0 None
let create () =
    let client = createClient -1
    state.Clients <- client :: state.Clients
    request client 1u 1us (words [2u])
    let globals =
        takeEvents client
        |> List.choose (function
            | 2u, 0, body -> Some (textAt body 4, uintAt body 0)
            | _ -> None)
        |> Map.ofList
    client, globals

let modern, globals = create ()
let legacy, _ = create ()
let bind client id version interfaceName =
    let name = globals.[interfaceName]
    let bytes = Text.Encoding.UTF8.GetBytes(interfaceName + "\000")
    let padding = Array.zeroCreate<byte> ((-bytes.Length) &&& 3)
    request client 2u 0us (Array.concat [words [name; uint32 bytes.Length]; bytes; padding; words [version; id]])

let initialSize = 1024u, 768u
let resizedSize = 1280u, 720u

// A v1 bind negotiates only its own events even in the same server as a v4 bind.
bind legacy 3u 1u "wl_output"
let initial = takeEvents legacy
equal [0; 1] (opcodes 3u initial)
equal initialSize (pairAt (payload 3u 1 initial) 4)
bind legacy 4u 1u "zxdg_output_manager_v1"
request legacy 4u 1us (words [5u; 3u])
let xdgInitial = takeEvents legacy
equal [0; 1; 2] (opcodes 5u xdgInitial)
equal initialSize (pairAt (payload 5u 1 xdgInitial) 0)
equal [] (opcodes 3u xdgInitial)

bind legacy 6u 1u "wl_seat"
request legacy 6u 0us (words [7u])
request legacy 6u 1us (words [8u])
bind legacy 9u 1u "zwp_linux_dmabuf_v1"
sendPointerAxis legacy 1u 0u 256
sendPointerFrame legacy
let devices = takeEvents legacy
for fd in legacy.FdsToSend do close fd |> ignore
legacy.FdsToSend.Clear()
equal [0] (opcodes 6u devices)  // capabilities, no name
equal [4] (opcodes 7u devices)  // axis, no frame
equal [0] (opcodes 8u devices)  // keymap, no repeat_info
equal [0; 0] (opcodes 9u devices)  // formats, no modifiers

bind modern 3u 4u "wl_output"
let coreInitial = takeEvents modern
equal [0; 1; 2; 3; 4; 5] (opcodes 3u coreInitial |> List.sort)
equal 2 (opcodes 3u coreInitial |> List.last)
equal initialSize (pairAt (payload 3u 1 coreInitial) 4)
bind modern 4u 3u "zxdg_output_manager_v1"
request modern 4u 1us (words [5u; 3u])
let xdgModern = takeEvents modern
equal [0; 1; 3; 4] (opcodes 5u xdgModern)
equal [2] (opcodes 3u xdgModern)
equal initialSize (pairAt (payload 5u 1 xdgModern) 0)
equal (textAt (payload 3u 4 coreInitial) 0) (textAt (payload 5u 3 xdgModern) 0)

bind legacy 10u 1u "zwlr_output_manager_v1"
let manager = takeEvents legacy
let headId = uintAt (payload 10u 0 manager) 0
let modeId = uintAt (payload headId 3 manager) 0
let serial = uintAt (payload 10u 1 manager) 0
equal initialSize (pairAt (payload modeId 0 manager) 0)
equal [0; 1; 3; 4; 5; 6; 7; 8] (opcodes headId manager |> List.sort)
equal (textAt (payload 3u 4 coreInitial) 0) (textAt (payload headId 0 manager) 0)

// Multiple binds to the same server snapshot get their own resources, not a new serial.
bind legacy 11u 2u "zwlr_output_manager_v1"
let otherManager = takeEvents legacy
let otherHead = uintAt (payload 11u 0 otherManager) 0
if otherHead = headId then failwith "binding reused the first manager's output head"
equal serial (uintAt (payload 11u 1 otherManager) 0)
equal [0; 1; 3; 4; 5; 6; 7; 8; 10; 11] (opcodes otherHead otherManager |> List.sort)

let custom id child command =
    request legacy 10u 0us (words [id; serial])
    request legacy id 0us (words [child; headId])
    request legacy child 1us (words [1280u; 720u; 0u])
    request legacy id command [||]

// Test/Apply cannot resize a physical output; a rejected request doesn't announce a new mode.
custom 12u 13u 3us
let refused = takeEvents legacy
equal [12u, 1] [for obj, opcode, _ in refused -> obj, opcode]

state.CanResizeOutput <- true
state.ApplyOutputSize <- fun (width, height) beforeEvents ->
    beforeEvents ()
    resizeOutputGeometry state width height
    true
custom 14u 15u 3us
let tested = takeEvents legacy
equal [14u, 0] [for obj, opcode, _ in tested -> obj, opcode]
equal initialSize (uint32 state.ScreenWidth, uint32 state.ScreenHeight)

custom 16u 17u 2us
let legacyResize = takeEvents legacy
let modernResize = takeEvents modern
let newMode = uintAt (payload headId 3 legacyResize) 0
let newSerial = uintAt (payload 10u 1 legacyResize) 0
if newSerial = serial || newMode = modeId then failwith "resized output did not advertise a new mode and serial"
equal (16u, 0) (legacyResize |> List.head |> fun (obj, opcode, _) -> obj, opcode)
equal resizedSize (pairAt (payload newMode 0 legacyResize) 0)
equal [3] (opcodes modeId legacyResize)  // finished
equal resizedSize (pairAt (payload 3u 1 legacyResize) 4)
equal [1] (opcodes 3u legacyResize)
equal [1; 2] (opcodes 5u legacyResize)
equal resizedSize (pairAt (payload 5u 1 legacyResize) 0)
equal [3u, 1; 5u, 1; 3u, 2] [for obj, opcode, _ in modernResize -> obj, opcode]
equal resizedSize (pairAt (payload 3u 1 modernResize) 4)
equal resizedSize (pairAt (payload 5u 1 modernResize) 0)

custom 18u 19u 2us
let stale = takeEvents legacy
equal [18u, 2] [for obj, opcode, _ in stale -> obj, opcode]

let late, _ = create ()
bind late 3u 4u "wl_output"
bind late 4u 3u "zxdg_output_manager_v1"
request late 4u 1us (words [5u; 3u])
bind late 6u 2u "zwlr_output_manager_v1"
let lateEvents = takeEvents late
let lateHead = uintAt (payload 6u 0 lateEvents) 0
let lateMode = uintAt (payload lateHead 3 lateEvents) 0
equal resizedSize (pairAt (payload 3u 1 lateEvents) 4)
equal resizedSize (pairAt (payload 5u 1 lateEvents) 0)
equal resizedSize (pairAt (payload lateMode 0 lateEvents) 0)
equal newSerial (uintAt (payload 6u 1 lateEvents) 0)
printfn "Negotiated output/input events and late output bind regression passed"
