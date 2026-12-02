#load "../src/RemoteDesktop.fs"
#load "../src/Streaming/Encoder.fs"
#load "../src/Streaming/Streaming.fs"
#load "../src/Streaming/WebSocketServer.fs"

open System
open System.IO
open System.Threading
open System.Collections.Concurrent
open Composit.WebSocketServer

type GatedStream() =
    inherit Stream()
    let entered = new ManualResetEventSlim(false)
    let release = new ManualResetEventSlim(false)
    let writes = ConcurrentQueue<byte[]>()
    member _.Entered = entered
    member _.Release() = release.Set()
    member _.Writes = writes.ToArray()
    override _.CanRead = false
    override _.CanSeek = false
    override _.CanWrite = true
    override _.Length = raise (NotSupportedException())
    override _.Position with get() = raise (NotSupportedException()) and set _ = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Read(_, _, _) = raise (NotSupportedException())
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength(_) = raise (NotSupportedException())
    override _.Write(buffer, offset, count) =
        entered.Set()
        release.Wait()
        writes.Enqueue(buffer.[offset .. offset + count - 1])

let awaitCondition condition =
    if not (SpinWait.SpinUntil(Func<bool>(condition), 3000)) then failwith "Timed out waiting for writer"
let assertEqual expected actual =
    if actual <> expected then failwithf "Expected %A, got %A" expected actual

// An in-flight write counts against the frame limit. Dropping a delta invalidates
// following deltas, but preserves already queued frames and resumes at the next IDR.
let run () =
    let stream = new GatedStream()
    let mutable requests = 0
    let writer = OutboundWriter(stream, (fun () -> stream.Release()), (fun () -> Interlocked.Increment(&requests) |> ignore), 2, 100)
    writer.Enqueue([| 1uy |], true, true)
    if not (stream.Entered.Wait(3000)) then failwith "Writer did not start"
    writer.Enqueue([| 2uy |], true, false)
    writer.Enqueue([| 3uy |], true, false)
    writer.Enqueue([| 4uy |], true, false)
    assertEqual 1 requests
    stream.Release()
    awaitCondition (fun () -> writer.PendingFrames = 0)
    writer.Enqueue([| 5uy |], true, true)
    writer.Enqueue([| 6uy |], true, false)
    awaitCondition (fun () -> stream.Writes.Length = 4)
    assertEqual [| 1uy; 2uy; 5uy; 6uy |] (stream.Writes |> Array.map Array.head)
    writer.Stop()

    // Byte limits include the write in progress, independently of the frame limit.
    let bytesStream = new GatedStream()
    let mutable byteRequests = 0
    let bytesWriter = OutboundWriter(bytesStream, (fun () -> bytesStream.Release()), (fun () -> Interlocked.Increment(&byteRequests) |> ignore), 10, 4)
    bytesWriter.Enqueue([| 1uy; 1uy; 1uy |], true, true)
    if not (bytesStream.Entered.Wait(3000)) then failwith "Writer did not start"
    bytesWriter.Enqueue([| 2uy; 2uy |], true, false)
    assertEqual 1 byteRequests
    bytesStream.Release()
    awaitCondition (fun () -> bytesWriter.PendingFrames = 0)
    bytesWriter.Enqueue([| 3uy |], true, true)
    awaitCondition (fun () -> bytesStream.Writes.Length = 2)
    assertEqual [| 1uy; 3uy |] (bytesStream.Writes |> Array.map Array.head)
    bytesWriter.Stop()

    // A full queue cannot silently discard control messages; it closes the viewer.
    // Stopping a stalled writer also returns without waiting for its blocked write.
    let controlStream = new GatedStream()
    let mutable closed = 0
    let controlWriter = OutboundWriter(controlStream, (fun () -> Interlocked.Exchange(&closed, 1) |> ignore; controlStream.Release()), ignore, 1, 100)
    controlWriter.Enqueue([| 1uy |], false, false)
    if not (controlStream.Entered.Wait(3000)) then failwith "Writer did not start"
    controlWriter.Enqueue([| 2uy |], false, false)
    assertEqual false controlWriter.Active
    awaitCondition (fun () -> Interlocked.CompareExchange(&closed, 0, 0) = 1)

run ()
printfn "WebSocket outbound queue regressions passed"
