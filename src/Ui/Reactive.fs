/// Reactive primitives - Signals and Effects
/// Minimal implementation for UI state management
module Composit.Ui.Reactive

open System.Collections.Generic

// =============================================================================
// Signal<'T> - Reactive state container
// =============================================================================

/// Tracks the current effect being evaluated (for dependency tracking)
let mutable private currentEffect: (unit -> unit) option = None

type Signal<'T when 'T: equality>(initial: 'T) =
    let mutable value = initial
    let subscribers = HashSet<unit -> unit>()

    member _.Value
        with get() =
            // Auto-subscribe current effect
            match currentEffect with
            | Some effect -> subscribers.Add(effect) |> ignore
            | None -> ()
            value
        and set(newValue) =
            if value <> newValue then
                value <- newValue
                // Notify all subscribers
                for sub in subscribers |> Seq.toArray do
                    sub()

    /// Read without subscribing
    member _.Peek() = value

    /// Update based on current value
    member this.Update(f: 'T -> 'T) =
        this.Value <- f (this.Peek())

    /// Manually subscribe
    member _.Subscribe(callback: unit -> unit) =
        subscribers.Add(callback) |> ignore

    /// Unsubscribe
    member _.Unsubscribe(callback: unit -> unit) =
        subscribers.Remove(callback) |> ignore

/// Create a signal with initial value
let signal<'T when 'T: equality> (initial: 'T) = Signal<'T>(initial)

/// Signal that skips equality check (for types with functions that don't support equality)
type RefSignal<'T>(initial: 'T) =
    let mutable value = initial
    let subscribers = HashSet<unit -> unit>()

    member _.Value
        with get() =
            match currentEffect with
            | Some effect -> subscribers.Add(effect) |> ignore
            | None -> ()
            value
        and set(newValue) =
            value <- newValue
            for sub in subscribers |> Seq.toArray do
                sub()

    member _.Peek() = value

    member this.Update(f: 'T -> 'T) =
        this.Value <- f (this.Peek())

    member _.Subscribe(callback: unit -> unit) =
        subscribers.Add(callback) |> ignore

/// Create a ref signal (always notifies, no equality check)
let refSignal<'T> (initial: 'T) = RefSignal<'T>(initial)

// =============================================================================
// Effect - Reactive side effect
// =============================================================================

/// Run an effect that re-executes when its signal dependencies change
let effect (fn: unit -> unit) : unit -> unit =
    let mutable disposed = false

    let rec run () =
        if not disposed then
            let prev = currentEffect
            currentEffect <- Some run
            try
                fn()
            finally
                currentEffect <- prev

    run()  // Run immediately

    // Return dispose function
    fun () -> disposed <- true

// =============================================================================
// Computed - Derived value (lazy, cached)
// =============================================================================

type Computed<'T when 'T: equality>(compute: unit -> 'T) =
    let mutable cached: 'T option = None
    let mutable dirty = true
    let subscribers = HashSet<unit -> unit>()

    let recompute () =
        let prev = currentEffect
        currentEffect <- Some (fun () -> dirty <- true; for s in subscribers |> Seq.toArray do s())
        try
            let newValue = compute()
            cached <- Some newValue
            dirty <- false
        finally
            currentEffect <- prev

    member _.Value =
        // Auto-subscribe current effect
        match currentEffect with
        | Some effect -> subscribers.Add(effect) |> ignore
        | None -> ()

        if dirty || cached.IsNone then
            recompute()
        cached.Value

/// Create a computed value
let computed<'T when 'T: equality> (compute: unit -> 'T) = Computed<'T>(compute)
