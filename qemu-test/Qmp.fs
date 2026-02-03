module Composit.QemuTest.Qmp

open System
open System.IO
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading

type QmpConnection(socketPath: string) =
    let mutable socket: Socket option = None
    let mutable stream: NetworkStream option = None
    let mutable reader: StreamReader option = None
    let mutable writer: StreamWriter option = None
    let lockObj = obj()

    member _.Connect() =
        let endpoint = UnixDomainSocketEndPoint(socketPath)
        let sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        sock.Connect(endpoint)
        socket <- Some sock
        let ns = new NetworkStream(sock, true)
        stream <- Some ns
        reader <- Some(new StreamReader(ns, Encoding.UTF8))
        writer <- Some(new StreamWriter(ns, UTF8Encoding(false), AutoFlush = true))

        // Read greeting
        let greeting = reader.Value.ReadLine()
        printfn "QMP Greeting: %s" greeting

        // Send qmp_capabilities to enter command mode
        let caps = """{"execute": "qmp_capabilities"}"""
        writer.Value.WriteLine(caps)
        let response = reader.Value.ReadLine()
        printfn "Capabilities response: %s" response

    member _.ExecuteCommand(command: string, ?args: JsonObject) : JsonNode option =
        lock lockObj (fun () ->
            let cmd = JsonObject()
            cmd["execute"] <- JsonValue.Create(command)
            match args with
            | Some a -> cmd["arguments"] <- a
            | None -> ()

            let cmdStr = cmd.ToJsonString()
            printfn "QMP> %s" cmdStr
            writer.Value.WriteLine(cmdStr)

            // Read response (may have events before the return)
            let rec readResponse () =
                let line = reader.Value.ReadLine()
                printfn "QMP< %s" line
                let json = JsonNode.Parse(line)
                if json.AsObject().ContainsKey("return") || json.AsObject().ContainsKey("error") then
                    Some json
                else
                    // It's an event, keep reading
                    readResponse()
            readResponse()
        )

    member this.Screendump(filename: string) =
        let args = JsonObject()
        args["filename"] <- JsonValue.Create(filename)
        this.ExecuteCommand("screendump", args) |> ignore

    member this.SendKey(key: string) =
        let args = JsonObject()
        let keys = JsonArray()
        let keyObj = JsonObject()
        keyObj["type"] <- JsonValue.Create("qcode")
        keyObj["data"] <- JsonValue.Create(key)
        keys.Add(keyObj)
        args["keys"] <- keys
        this.ExecuteCommand("send-key", args) |> ignore

    member this.HumanMonitorCommand(cmd: string) =
        let args = JsonObject()
        args["command-line"] <- JsonValue.Create(cmd)
        this.ExecuteCommand("human-monitor-command", args)

    member this.QueryStatus() =
        this.ExecuteCommand("query-status")

    member this.Stop() =
        this.ExecuteCommand("stop") |> ignore

    member this.Continue() =
        this.ExecuteCommand("cont") |> ignore

    member this.Quit() =
        try
            this.ExecuteCommand("quit") |> ignore
        with _ -> ()

    interface IDisposable with
        member _.Dispose() =
            reader |> Option.iter (fun r -> r.Dispose())
            writer |> Option.iter (fun w -> w.Dispose())
            stream |> Option.iter (fun s -> s.Dispose())
            socket |> Option.iter (fun s -> s.Dispose())
