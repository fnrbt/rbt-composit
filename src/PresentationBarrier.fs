module Composit.PresentationBarrier

open System.Collections.Generic

/// Track which scene reached each active output. Queuing a KMS flip is not presentation.
/// Identity (rather than structural equality) distinguishes consecutive lock sessions.
type PresentationBarrier<'Scene when 'Scene : not struct>() =
    let pending = Dictionary<uint32, 'Scene>()
    let visible = Dictionary<uint32, 'Scene>()
    member _.Submit(output, scene: 'Scene option) =
        match scene with
        | Some s -> pending.[output] <- s
        | None -> pending.Remove(output) |> ignore
    member _.Complete(output) =
        match pending.TryGetValue(output) with
        | true, s -> visible.[output] <- s; pending.Remove(output) |> ignore
        | _ -> visible.Remove(output) |> ignore
    member _.AllVisible(outputs: seq<uint32>, scene: 'Scene) =
        use it = outputs.GetEnumerator()
        let mutable next = it.MoveNext()
        let mutable ok = next
        while next && ok do
            match visible.TryGetValue(it.Current) with
            | true, shown when obj.ReferenceEquals(scene, shown) -> next <- it.MoveNext()
            | _ -> ok <- false
        ok
    member _.Reset() = pending.Clear(); visible.Clear()
