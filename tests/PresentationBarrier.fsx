#load "../src/PresentationBarrier.fs"
open Composit.PresentationBarrier
let barrier = PresentationBarrier<obj>()
let a, b = obj(), obj()
let outputs = [1u; 2u]
let expect yes = if not yes then failwith "Incorrect lock presentation acknowledgement"
barrier.Submit(1u, Some a); barrier.Submit(2u, Some a)
expect (not (barrier.AllVisible(outputs, a)))
barrier.Complete 2u
expect (not (barrier.AllVisible(outputs, a)))
barrier.Complete 1u
expect (barrier.AllVisible(outputs, a))
barrier.Submit(1u, Some b); barrier.Complete 1u
expect (not (barrier.AllVisible(outputs, b)))
barrier.Submit(2u, Some b); barrier.Complete 2u
expect (barrier.AllVisible(outputs, b))
barrier.Reset()
expect (not (barrier.AllVisible(outputs, b)))
expect (not (barrier.AllVisible(Seq.empty, b)))
printfn "Presentation barrier: independent outputs, replacement session, VT reset passed"
