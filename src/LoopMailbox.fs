module Composit.LoopMailbox

open System
open System.Collections.Generic
open System.ComponentModel
open System.Runtime.InteropServices
open System.Threading.Tasks
open Rbt.EventLoop.EventLoop

module private Wake =
    [<DllImport("libc", SetLastError = true)>]
    extern int eventfd(uint32 initial, int flags)
    [<DllImport("libc", SetLastError = true)>]
    extern int eventfd_read(int fd, uint64& value)
    [<DllImport("libc", SetLastError = true)>]
    extern int eventfd_write(int fd, uint64 value)
    [<DllImport("libc")>]
    extern int close(int fd)

    let rec signal fd =
        if eventfd_write(fd, 1UL) < 0 then
            match Marshal.GetLastPInvokeError() with
            | 4 -> signal fd // EINTR
            | 11 -> () // already readable
            | error -> raise (Win32Exception(error))

    let rec consume fd =
        let mutable count = 0UL
        if eventfd_read(fd, &count) < 0 then
            match Marshal.GetLastPInvokeError() with
            | 4 -> consume fd
            | 11 -> ()
            | error -> raise (Win32Exception(error))

/// Workers may request transitions; only the compositor loop executes them.
/// Owner-originated calls (e.g. a D-Bus callback or key binding) must never wait on themselves.
type LoopMailbox(loop: IoUringEventLoop) =
    let owner = Environment.CurrentManagedThreadId
    let pending = Queue<(unit -> unit) * (unit -> unit)>()
    let mutable stopped = false
    let fd = Wake.eventfd(0u, 0x80800) // EFD_CLOEXEC | EFD_NONBLOCK
    do if fd < 0 then raise (Win32Exception(Marshal.GetLastPInvokeError()))
    let source = loop.AddFd(fd, PollFlags.In, fun _ ->
        Wake.consume fd
        // Only the batch present at wakeup: more arrivals get another loop turn.
        let count = lock pending (fun () -> pending.Count)
        for _ in 1 .. count do
            let run, _ = lock pending (fun () -> pending.Dequeue())
            run())

    member _.Invoke(action: unit -> 'T) : 'T =
        if Environment.CurrentManagedThreadId = owner then action() else
        let result = TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)
        lock pending (fun () ->
            if stopped then raise (ObjectDisposedException("LoopMailbox"))
            let run () =
                try result.SetResult(action())
                with error -> result.SetException(error)
            pending.Enqueue((run, fun () -> result.SetException(ObjectDisposedException("LoopMailbox"))))
            Wake.signal fd)
        result.Task.GetAwaiter().GetResult()

    interface IDisposable with
        member _.Dispose() =
            lock pending (fun () ->
                if not stopped then
                    stopped <- true
                    loop.RemoveSource(source)
                    Wake.close fd |> ignore
                    while pending.Count > 0 do
                        let _, cancel = pending.Dequeue()
                        cancel())
