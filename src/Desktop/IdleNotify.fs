/// Composit.Desktop.IdleNotify
///
/// ext-idle-notify-v1 (ext_idle_notifier_v1): clients register a timeout and get `idled`
/// after that many ms with no keyboard/pointer input, then `resumed` on the next input.
/// The main loop updates CompositorState.LastInputTime (via markInput) and calls reconcile
/// each frame. Foundation for screensavers / auto-lock (swayidle).
module Composit.Desktop.IdleNotify

open Composit.Compositor

module W = Rbt.Wayland.WlProtocol

let private dispatch (client: Client) (state: CompositorState) (objectId: uint32) (opcode: uint16) (payload: byte[]) (off: int) =
    let span = System.ReadOnlySpan<byte>(payload, off, payload.Length - off)
    match client.Objects.TryFind objectId with
    | Some IdleNotifier ->
        match W.decodeExtIdleNotifierV1Request span (int opcode) with
        // input-idle (v2) excludes idle-inhibitors; we treat it the same for now.
        | Some (W.ExtIdleNotifierV1Request.GetIdleNotification(id, timeout, _seat))
        | Some (W.ExtIdleNotifierV1Request.GetInputIdleNotification(id, timeout, _seat)) ->
            client.Objects <- client.Objects.Add(id, IdleNotificationObj { Id = id; Timeout = timeout; Idled = false })
        | Some W.ExtIdleNotifierV1Request.Destroy -> retireObject client objectId
        | None -> ()
    | Some (IdleNotificationObj _) when opcode = 0us -> retireObject client objectId
    | _ -> ()

/// Per-frame: fire idled/resumed on each notification from the elapsed input-idle time.
/// Returns the clients written to (caller flushes — runs outside message dispatch).
let reconcile (state: CompositorState) (now: int64) : Client list =
    let elapsed = now - state.LastInputTime
    let mutable touched = []
    for c in state.Clients do
        let mutable wrote = false
        for KeyValue(nid, o) in c.Objects do
            match o with
            | IdleNotificationObj n ->
                if not n.Idled && elapsed >= int64 n.Timeout then
                    c.SendOffset <- c.SendOffset + W.encodeExtIdleNotificationV1Idled (System.Span<byte>(c.SendBuffer, c.SendOffset, c.SendBuffer.Length - c.SendOffset)) nid
                    n.Idled <- true; wrote <- true
                elif n.Idled && elapsed < int64 n.Timeout then
                    c.SendOffset <- c.SendOffset + W.encodeExtIdleNotificationV1Resumed (System.Span<byte>(c.SendBuffer, c.SendOffset, c.SendBuffer.Length - c.SendOffset)) nid
                    n.Idled <- false; wrote <- true
            | _ -> ()
        if wrote then touched <- c :: touched
    touched

let register (state: CompositorState) = state.IdleDispatch <- dispatch
