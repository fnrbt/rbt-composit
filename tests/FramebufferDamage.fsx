open System
open System.Runtime.InteropServices
open Composit.Compositor
open Rbt.Renderer

let equal expected actual =
    if expected <> actual then failwithf "expected %A, got %A" expected actual

let makeBuffer (bytes: byte[]) =
    { Id = 7u; Width = 2; Height = 2; Stride = 12; Format = 0u
      Data = Some (ShmData(Memory<byte>(bytes), 12)); RawData = 0n
      CommittedUses = 0; WireAlive = true; RefCount = 1; Pool = None; PoolOffset = 0
      CachedFramebuffer = None; GlTex2D = 0u; GlTexDirty = true }
let pixels (buffer: WlBuffer) =
    MemoryMarshal.AsBytes(buffer.CachedFramebuffer.Value.Px.Span).ToArray()
let draw buffer = Composit.Program.drawSurfaceToContext (DrawContext()) buffer 0.0f 0.0f

let aData = [| 1uy;2uy;3uy;4uy; 5uy;6uy;7uy;8uy; 90uy;90uy;90uy;90uy; 9uy;10uy;11uy;12uy; 13uy;14uy;15uy;16uy |]
let bData = Array.create 20 42uy
let a, b = makeBuffer aData, makeBuffer bData
draw a
draw b
equal [| 1uy;2uy;3uy;4uy;5uy;6uy;7uy;8uy;9uy;10uy;11uy;12uy;13uy;14uy;15uy;16uy |] (pixels a)
equal (Array.create 16 42uy) (pixels b)
// The two wire IDs collide, but the emitted image for A must remain A's.
equal 1uy (pixels a).[0]
BufferDamage.clear a
// Two commits before a frame retain both damaged rectangles independently of GPU consumption.
aData.[0] <- 21uy
aData.[16] <- 31uy
let r1 = { X = 0; Y = 0; Width = 1; Height = 1 }
let r2 = { X = 1; Y = 1; Width = 1; Height = 1 }
BufferDamage.markBufferDamage a false [] [r1]
BufferDamage.markBufferDamage a false [] [r2]
equal (Some [r2; r1]) (BufferDamage.getDamage a)
BufferDamage.clear a
draw a
let result = pixels a
equal 21uy result.[0]
equal 31uy result.[12]
equal 5uy result.[4]
equal 9uy result.[8]
equal None (BufferDamage.clip 2 2 { X = Int32.MaxValue; Y = 0; Width = 20; Height = 1 })
equal (Some (0, 0, 1, 2)) (BufferDamage.clip 2 2 { X = -1; Y = 0; Width = 2; Height = 2 })
BufferDamage.markBufferDamage a false [r1] []
equal None (BufferDamage.getDamage a)

// DRM's padding is not part of the packed authoritative image.
let source = [| 1uy;2uy;3uy;4uy;5uy;6uy;7uy;8uy;9uy;10uy;11uy;12uy;13uy;14uy;15uy;16uy |]
let scanout = Array.create 24 0xccuy
let handle = GCHandle.Alloc(scanout, GCHandleType.Pinned)
try Composit.DrmBackend.copyPackedToDumb source (handle.AddrOfPinnedObject()) 12 2 2
finally handle.Free()
equal [| 1uy;2uy;3uy;4uy;5uy;6uy;7uy;8uy;0xccuy;0xccuy;0xccuy;0xccuy;9uy;10uy;11uy;12uy;13uy;14uy;15uy;16uy;0xccuy;0xccuy;0xccuy;0xccuy |] scanout
printfn "Framebuffer damage and pitch regressions passed"
