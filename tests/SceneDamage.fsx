open Rbt.Renderer
open Composit.Compositor

let equal expected actual = if expected <> actual then failwithf "expected %A, got %A" expected actual
let scene = Framebuffer.create 6 4 Color.black
let source = Framebuffer.create 2 2 (Color.rgb 20uy 30uy 40uy)
let overlay = Framebuffer.create 1 1 (Color.rgb 2uy 3uy 4uy)
let cmds = [ Clear Color.black; Group(Matrix3x2.translate 1.0 1.0, 1.0, [Blit(source, vec2 0.0 0.0, 1.0)]); Blit(overlay, vec2 5.0 0.0, 1.0) ]
let render target =
    let backend = Raster.create()
    backend.InitInto target
    backend.Submit cmds
    backend.Finish() |> ignore
render scene
source.Px.Span.[0] <- 0xff123456u
let damage = [{ X = 0; Y = 0; Width = 1; Height = 1 }]
if not (Composit.Backend.SceneDamage.tryUpdate scene cmds source damage) then failwith "opaque disjoint update should be incremental"
let expected = Framebuffer.create 6 4 Color.black
render expected
equal (expected.Px.ToArray()) (scene.Px.ToArray())
source.Px.Span.[0] <- 0x00123456u
if Composit.Backend.SceneDamage.tryUpdate scene cmds source damage then failwith "translucent update must repaint the background"
source.Px.Span.[0] <- 0xff123456u
let covered = cmds @ [Blit(overlay, vec2 1.0 1.0, 1.0)]
if Composit.Backend.SceneDamage.tryUpdate scene covered source damage then failwith "overlap must fall back"
printfn "Scene damage regression passed"
