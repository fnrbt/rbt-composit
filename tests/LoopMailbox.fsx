open System
open System.Threading.Tasks
open Rbt.EventLoop.EventLoop
open Composit.LoopMailbox

let run () =
    use loop = new IoUringEventLoop(16u)
    use mailbox = new LoopMailbox(loop)
    let owner = Environment.CurrentManagedThreadId
    let mutable transitions = 0
    let workers = Array.init 4 (fun _ -> Task.Run(fun () ->
        mailbox.Invoke(fun () ->
            if Environment.CurrentManagedThreadId <> owner then failwith "Transition escaped owner thread"
            transitions <- transitions + 1
            // A portal callback or key binding may already be on the owner thread.
            mailbox.Invoke(fun () -> transitions))))
    let completed = Task.WhenAll workers
    let deadline = Environment.TickCount64 + 3000L
    while not completed.IsCompleted && Environment.TickCount64 < deadline do loop.Dispatch(10) |> ignore
    if not completed.IsCompleted || Array.sort completed.Result <> [|1;2;3;4|] then
        failwith "Lost, duplicated, or blocked control transition"
    printfn "Loop mailbox: concurrent callers and nested owner invocation passed"
run()
