/// Network-based test control server for the compositor
/// Provides JSON-RPC style commands for automated testing
module Composit.TestControl

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading

// =============================================================================
// Command Types
// =============================================================================

/// Commands that can be sent to the compositor
[<JsonConverter(typeof<JsonStringEnumConverter>)>]
type CommandType =
    | Screenshot = 0
    | Click = 1
    | MoveMouse = 2
    | KeyPress = 3
    | KeyRelease = 4
    | LaunchProgram = 5
    | MoveWindow = 6
    | ResizeWindow = 7
    | CloseWindow = 8
    | FocusWindow = 9
    | GetState = 10
    | GetWindows = 11
    | GetScreenSize = 12
    | Ping = 13
    | Quit = 14

/// Command request from client
type CommandRequest = {
    [<JsonPropertyName("cmd")>]
    Command: string
    [<JsonPropertyName("args")>]
    Args: JsonElement option
}

/// Response to client
type CommandResponse = {
    [<JsonPropertyName("success")>]
    Success: bool
    [<JsonPropertyName("data")>]
    Data: obj option
    [<JsonPropertyName("error")>]
    Error: string option
}

// =============================================================================
// Command Handlers (to be wired up by compositor)
// =============================================================================

type ScreenshotResult = {
    Path: string
    Width: int
    Height: int
}

type WindowInfo = {
    Id: int
    Title: string
    AppId: string
    X: int
    Y: int
    Width: int
    Height: int
    Focused: bool
}

/// Arguments of `startrecord` (output coordinates; omitted fields use defaults).
type StartRecordArgs = {
    Path: string
    Fps: int option
    X: int option
    Y: int option
    Width: int option
    Height: int option
    Quality: int option
}

/// A result that is finished off the compositor thread (e.g. finalizing a
/// recording). The connection thread waits for it, so the event loop is not
/// blocked while the response is pending.
type DeferredResult = DeferredResult of System.Threading.Tasks.Task<Result<obj, string>>

type StateInfo = {
    ScreenWidth: int
    ScreenHeight: int
    PointerX: float
    PointerY: float
    FocusedWindowId: int option
    FrameCount: uint64
    WindowCount: int
    ClientCount: int
}

/// Callbacks for handling commands
type CommandHandlers = {
    /// Take a screenshot and save to path. Returns (width, height)
    Screenshot: string -> Result<ScreenshotResult, string>
    /// Click at screen coordinates
    Click: int * int -> Result<unit, string>
    /// Move mouse to screen coordinates
    MoveMouse: int * int -> Result<unit, string>
    /// Press the left mouse button at screen coordinates (without releasing).
    /// Used together with MoveMouse + MouseUp to drive drag-and-drop.
    MouseDown: int * int -> Result<unit, string>
    /// Release the left mouse button at screen coordinates.
    MouseUp: int * int -> Result<unit, string>
    Scroll: float * float -> Result<unit, string>
    /// Press a key (keycode)
    KeyPress: uint32 -> Result<unit, string>
    /// Release a key (keycode)
    KeyRelease: uint32 -> Result<unit, string>
    /// Launch a program (command)
    LaunchProgram: string -> Result<int, string>  // Returns PID
    /// Move a window by ID
    MoveWindow: int * int * int -> Result<unit, string>  // id, x, y
    /// Resize a window by ID
    ResizeWindow: int * int * int -> Result<unit, string>  // id, w, h
    /// Close a window by ID
    CloseWindow: int -> Result<unit, string>
    /// Focus a window by ID
    FocusWindow: int -> Result<unit, string>
    /// Get compositor state
    GetState: unit -> StateInfo
    /// Get all windows
    GetWindows: unit -> WindowInfo list
    /// Start recording the output to a file
    StartRecord: StartRecordArgs -> Result<unit, string>
    /// Stop the current recording; the deferred result is {path, frames, durationMs}
    /// once the file is finalized
    StopRecord: unit -> Result<DeferredResult, string>
    /// Request compositor quit
    Quit: unit -> unit
}

// =============================================================================
// JSON Helpers
// =============================================================================

let private jsonOptions =
    let opts = JsonSerializerOptions()
    opts.PropertyNamingPolicy <- JsonNamingPolicy.CamelCase
    opts.WriteIndented <- false
    opts

let private parseArgs<'T> (args: JsonElement option) : Result<'T, string> =
    match args with
    | Some elem ->
        try
            Ok (elem.Deserialize<'T>(jsonOptions))
        with ex ->
            Error (sprintf "Failed to parse args: %s" ex.Message)
    | None ->
        Error "Missing args"

let private serializeResponse (resp: CommandResponse) =
    JsonSerializer.Serialize(resp, jsonOptions)

// =============================================================================
// Command Processing
// =============================================================================

let private processCommand (handlers: CommandHandlers) (request: CommandRequest) : CommandResponse =
    let success data = { Success = true; Data = Some data; Error = None }
    let successUnit () = { Success = true; Data = None; Error = None }
    let failure msg = { Success = false; Data = None; Error = Some msg }

    try
        match request.Command.ToLowerInvariant() with
        | "ping" ->
            success (box "pong")

        | "screenshot" ->
            match parseArgs<{| path: string |}> request.Args with
            | Ok args ->
                match handlers.Screenshot args.path with
                | Ok result -> success (box result)
                | Error e -> failure e
            | Error e -> failure e

        | "click" ->
            match parseArgs<{| x: int; y: int |}> request.Args with
            | Ok args ->
                match handlers.Click(args.x, args.y) with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "movemouse" | "move_mouse" ->
            match parseArgs<{| x: int; y: int |}> request.Args with
            | Ok args ->
                match handlers.MoveMouse(args.x, args.y) with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "mousedown" | "mouse_down" ->
            match parseArgs<{| x: int; y: int |}> request.Args with
            | Ok args ->
                match handlers.MouseDown(args.x, args.y) with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "mouseup" | "mouse_up" ->
            match parseArgs<{| x: int; y: int |}> request.Args with
            | Ok args ->
                match handlers.MouseUp(args.x, args.y) with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "scroll" ->
            match parseArgs<{| vertical: float; horizontal: float |}> request.Args with
            | Ok args ->
                match handlers.Scroll(args.vertical, args.horizontal) with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "keypress" | "key_press" ->
            match parseArgs<{| keycode: uint32 |}> request.Args with
            | Ok args ->
                match handlers.KeyPress args.keycode with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "keyrelease" | "key_release" ->
            match parseArgs<{| keycode: uint32 |}> request.Args with
            | Ok args ->
                match handlers.KeyRelease args.keycode with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "launch" | "launchprogram" | "launch_program" ->
            match parseArgs<{| command: string |}> request.Args with
            | Ok args ->
                match handlers.LaunchProgram args.command with
                | Ok pid -> success (box {| pid = pid |})
                | Error e -> failure e
            | Error e -> failure e

        | "movewindow" | "move_window" ->
            match parseArgs<{| id: int; x: int; y: int |}> request.Args with
            | Ok args ->
                match handlers.MoveWindow(args.id, args.x, args.y) with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "resizewindow" | "resize_window" ->
            match parseArgs<{| id: int; width: int; height: int |}> request.Args with
            | Ok args ->
                match handlers.ResizeWindow(args.id, args.width, args.height) with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "closewindow" | "close_window" ->
            match parseArgs<{| id: int |}> request.Args with
            | Ok args ->
                match handlers.CloseWindow args.id with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "focuswindow" | "focus_window" ->
            match parseArgs<{| id: int |}> request.Args with
            | Ok args ->
                match handlers.FocusWindow args.id with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "getstate" | "get_state" | "state" ->
            let state = handlers.GetState()
            success (box state)

        | "getwindows" | "get_windows" | "windows" ->
            let windows = handlers.GetWindows()
            success (box windows)

        | "getscreensize" | "get_screen_size" | "screensize" ->
            let state = handlers.GetState()
            success (box {| width = state.ScreenWidth; height = state.ScreenHeight |})

        | "startrecord" | "start_record" ->
            match parseArgs<StartRecordArgs> request.Args with
            | Ok args when String.IsNullOrWhiteSpace args.Path -> failure "Missing path"
            | Ok args ->
                match handlers.StartRecord args with
                | Ok () -> successUnit()
                | Error e -> failure e
            | Error e -> failure e

        | "stoprecord" | "stop_record" ->
            match handlers.StopRecord() with
            | Ok deferred -> success (box deferred)
            | Error e -> failure e

        | "quit" | "exit" ->
            handlers.Quit()
            successUnit()

        | unknown ->
            failure (sprintf "Unknown command: %s" unknown)
    with ex ->
        failure (sprintf "Exception: %s" ex.Message)

// =============================================================================
// TCP Server
// =============================================================================

type TestControlServer(port: int, handlers: CommandHandlers, owner: Composit.LoopMailbox.LoopMailbox) =
    let mutable listener: TcpListener option = None
    let mutable running = false
    let mutable serverThread: Thread option = None

    /// Process a single client connection
    let handleClient (client: TcpClient) =
        client.NoDelay <- true  // Disable Nagle for immediate sends
        use stream = client.GetStream()
        stream.ReadTimeout <- 30000  // 30 second read timeout
        let utf8NoBom = System.Text.UTF8Encoding(false)
        use reader = new StreamReader(stream, utf8NoBom)
        use writer = new StreamWriter(stream, utf8NoBom, AutoFlush = true)

        try
            // Let ReadLine block naturally - no DataAvailable polling
            let mutable line = reader.ReadLine()
            while line <> null && running do
                if not (String.IsNullOrEmpty(line)) then
                    try
                        let request = JsonSerializer.Deserialize<CommandRequest>(line, jsonOptions)
                        let response = owner.Invoke(fun () -> processCommand handlers request)
                        // Finish deferred results here, off the compositor thread.
                        let response =
                            match response.Data with
                            | Some (:? DeferredResult as deferred) ->
                                let (DeferredResult task) = deferred
                                try
                                    match task.Result with
                                    | Ok data -> { response with Data = Some data }
                                    | Error e -> { Success = false; Data = None; Error = Some e }
                                with ex ->
                                    let ex = match ex with :? AggregateException as a when a.InnerException <> null -> a.InnerException | _ -> ex
                                    { Success = false; Data = None; Error = Some ex.Message }
                            | _ -> response
                        let responseJson = serializeResponse response
                        writer.WriteLine(responseJson)
                    with ex ->
                        let errorResponse = { Success = false; Data = None; Error = Some (sprintf "Parse error: %s" ex.Message) }
                        writer.WriteLine(serializeResponse errorResponse)
                line <- reader.ReadLine()
        with
        | :? IOException -> ()  // Client disconnected or timeout
        | ex -> printfn "[test-control] Client error: %s" ex.Message

        client.Close()

    /// Server loop
    let serverLoop () =
        match listener with
        | None -> ()
        | Some l ->
            while running do
                try
                    let client = l.AcceptTcpClient()
                    ThreadPool.QueueUserWorkItem(fun _ -> handleClient client) |> ignore
                with ex ->
                    if running then
                        printfn "[test-control] Server error: %s" ex.Message

    /// Start the server
    member _.Start() =
        if running then ()
        else
            try
                // Loopback only: this control socket has launch_program (host RCE) — never expose it.
                let l = TcpListener(IPAddress.Loopback, port)
                l.Start()
                listener <- Some l
                running <- true

                let thread = Thread(ThreadStart(serverLoop))
                thread.IsBackground <- true
                thread.Start()
                serverThread <- Some thread

                printfn "[test-control] Server started on port %d" port
            with ex ->
                printfn "[test-control] Failed to start server: %s" ex.Message

    /// Stop the server
    member _.Stop() =
        running <- false
        match listener with
        | Some l ->
            l.Stop()
            listener <- None
        | None -> ()

        match serverThread with
        | Some t when t.IsAlive ->
            t.Join(1000) |> ignore
        | _ -> ()
        serverThread <- None

        printfn "[test-control] Server stopped"

    /// Check if server is running
    member _.IsRunning = running

    interface IDisposable with
        member this.Dispose() = this.Stop()

// =============================================================================
// Convenience Functions
// =============================================================================

/// Create default handlers that do nothing (for testing)
let defaultHandlers () : CommandHandlers = {
    Screenshot = fun _ -> Error "Not implemented"
    Click = fun _ -> Error "Not implemented"
    MoveMouse = fun _ -> Error "Not implemented"
    MouseDown = fun _ -> Error "Not implemented"
    MouseUp = fun _ -> Error "Not implemented"
    KeyPress = fun _ -> Error "Not implemented"
    Scroll = fun _ -> Error "Not implemented"
    KeyRelease = fun _ -> Error "Not implemented"
    LaunchProgram = fun _ -> Error "Not implemented"
    MoveWindow = fun _ -> Error "Not implemented"
    ResizeWindow = fun _ -> Error "Not implemented"
    CloseWindow = fun _ -> Error "Not implemented"
    FocusWindow = fun _ -> Error "Not implemented"
    GetState = fun () -> { ScreenWidth = 0; ScreenHeight = 0; PointerX = 0.0; PointerY = 0.0; FocusedWindowId = None; FrameCount = 0UL; WindowCount = 0; ClientCount = 0 }
    GetWindows = fun () -> []
    StartRecord = fun _ -> Error "Not implemented"
    StopRecord = fun () -> Error "Not implemented"
    Quit = fun () -> ()
}

/// Create a test control server with handlers
let createServer port handlers owner =
    new TestControlServer(port, handlers, owner)

// =============================================================================
// Client Helper (for tests)
// =============================================================================

/// Simple synchronous client for sending commands
type TestControlClient(host: string, port: int) =
    let mutable client: TcpClient option = None
    let mutable reader: StreamReader option = None
    let mutable writer: StreamWriter option = None

    member _.Connect() =
        try
            let c = new TcpClient(host, port)
            c.ReceiveTimeout <- 10000  // 10 second read timeout
            c.SendTimeout <- 10000
            c.NoDelay <- true  // Disable Nagle for immediate sends
            client <- Some c
            let stream = c.GetStream()
            let utf8NoBom = System.Text.UTF8Encoding(false)
            reader <- Some (new StreamReader(stream, utf8NoBom))
            writer <- Some (new StreamWriter(stream, utf8NoBom, AutoFlush = true))
            true
        with ex ->
            printfn "[test-client] Connect failed: %s" ex.Message
            false

    member _.SendCommand(cmd: string, ?args: obj) : Result<JsonElement option, string> =
        match writer, reader with
        | Some w, Some r ->
            try
                let request =
                    match args with
                    | Some a ->
                        let argsJson = JsonSerializer.SerializeToElement(a, jsonOptions)
                        sprintf """{"cmd":"%s","args":%s}""" cmd (argsJson.GetRawText())
                    | None ->
                        sprintf """{"cmd":"%s"}""" cmd

                w.WriteLine(request)

                let response = r.ReadLine()
                if String.IsNullOrEmpty(response) then
                    Error "Empty response"
                else
                    let resp = JsonSerializer.Deserialize<{| success: bool; data: JsonElement option; error: string option |}>(response, jsonOptions)
                    if resp.success then
                        Ok resp.data
                    else
                        Error (resp.error |> Option.defaultValue "Unknown error")
            with ex ->
                Error (sprintf "Send failed: %s" ex.Message)
        | _ ->
            Error "Not connected"

    member this.Ping() =
        match this.SendCommand("ping") with
        | Ok _ -> true
        | Error _ -> false

    member this.Screenshot(path: string) =
        this.SendCommand("screenshot", {| path = path |})

    member this.Click(x: int, y: int) =
        this.SendCommand("click", {| x = x; y = y |})

    member this.MoveMouse(x: int, y: int) =
        this.SendCommand("move_mouse", {| x = x; y = y |})

    member this.KeyPress(keycode: uint32) =
        this.SendCommand("key_press", {| keycode = keycode |})

    member this.LaunchProgram(command: string) =
        this.SendCommand("launch", {| command = command |})

    member this.MoveWindow(id: int, x: int, y: int) =
        this.SendCommand("move_window", {| id = id; x = x; y = y |})

    member this.GetState() =
        this.SendCommand("get_state")

    member this.GetWindows() =
        this.SendCommand("get_windows")

    member this.Quit() =
        this.SendCommand("quit") |> ignore

    member _.Disconnect() =
        reader |> Option.iter (fun r -> r.Dispose())
        writer |> Option.iter (fun w -> w.Dispose())
        client |> Option.iter (fun c -> c.Close())
        reader <- None
        writer <- None
        client <- None

    interface IDisposable with
        member this.Dispose() = this.Disconnect()
