open System
open System.IO
open System.Runtime.InteropServices
open Composit.Compositor

[<DllImport("libc")>]
extern int dup(int fd)

let bytes (values: int list) = values |> List.collect (BitConverter.GetBytes >> Array.toList) |> Array.ofList
let state = CompositorState.create ()
let clientA = createClient 100
let clientB = createClient 101
let path = Path.GetTempFileName()
use file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite ||| FileShare.Delete)
file.SetLength(8192L)
file.WriteByte(0x5auy)
file.Flush()
let fd = int (file.SafeFileHandle.DangerousGetHandle())
let setup client =
    Handlers.shmCreatePool client state 0u (bytes [10; 4096]) 0 (dup fd)
    Handlers.shmPoolCreateBuffer client state 10u (bytes [11; 0; 1; 1; 4; 0]) 0
    Handlers.compositorCreateSurface client state 0u (bytes [12]) 0
    let pool = match client.Objects.[10u] with ShmPool p -> p | _ -> failwith "missing pool"
    let buffer = match client.Objects.[11u] with Buffer b -> b | _ -> failwith "missing buffer"
    let surface = match client.Objects.[12u] with Surface s -> s | _ -> failwith "missing surface"
    Handlers.surfaceAttach client state 12u (bytes [11; 0; 0]) 0
    Handlers.surfaceCommit client state 12u [||] 0
    pool, buffer, surface
let poolA, bufferA, surfaceA = setup clientA
let poolB, bufferB, surfaceB = setup clientB
let pixel buffer =
    match buffer.Data with
    | Some (ShmData(memory, _)) -> memory.Span.[0]
    | _ -> failwith "buffer backing was released prematurely"
if pixel bufferA <> 0x5auy || pixel bufferB <> 0x5auy then failwith "incorrect initial pixels"
// A wire buffer may be destroyed while its committed pixels remain visible.
destroyBuffer bufferA
Handlers.shmPoolResize clientA state 10u (bytes [8192]) 0
if pixel bufferA <> 0x5auy || pixel bufferB <> 0x5auy then failwith "resize invalidated a live buffer"
destroyPool poolA
if pixel bufferA <> 0x5auy then failwith "pool destruction invalidated a committed buffer"
releaseSurfaceBuffers surfaceA
if bufferA.Data.IsSome then failwith "last surface reference did not release backing"
if pixel bufferB <> 0x5auy then failwith "colliding client IDs invalidated another client"
destroyPool poolB
destroyBuffer bufferB
releaseSurfaceBuffers surfaceB
if bufferB.Data.IsSome then failwith "second backing was not released"
File.Delete path
printfn "SHM buffer lifetime regression passed"
