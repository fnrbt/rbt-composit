/// Composit.Desktop.SessionLock
///
/// ext-session-lock-v1 (ext_session_lock_manager_v1): a lock client (swaylock) locks the
/// session. While CompositorState.SessionLock is set, renderScene shows only the lock
/// surface and the input paths withhold events from apps. lock -> get_lock_surface
/// (configure to output size) -> client commits a buffer -> `locked` (sent by reconcile).
/// If the lock client dies without unlock_and_destroy the session stays locked (by design).
module Composit.Desktop.SessionLock

open Composit.Compositor

module W = Rbt.Wayland.WlProtocol

let private dispatch (client: Client) (state: CompositorState) (objectId: uint32) (opcode: uint16) (payload: byte[]) (off: int) =
    let span = System.ReadOnlySpan<byte>(payload, off, payload.Length - off)
    match client.Objects.TryFind objectId with
    | Some SessionLockManager ->
        match W.decodeExtSessionLockManagerV1Request span (int opcode) with
        | Some (W.ExtSessionLockManagerV1Request.Lock id) ->
            let lock = { WlSessionLock.Id = id; OwnerClientFd = client.Fd; LockSurface = None; LockedSent = false }
            client.Objects <- client.Objects.Add(id, SessionLockObj lock)
            let hasOwner =
                state.SessionLock |> Option.exists (fun active ->
                    state.Clients |> List.exists (fun c ->
                        c.Fd = active.OwnerClientFd &&
                        (c.Objects |> Map.exists (fun _ o ->
                            match o with
                            | SessionLockObj existing -> obj.ReferenceEquals(existing, active)
                            | _ -> false))))
            if hasOwner then
                client.SendOffset <- client.SendOffset + W.encodeExtSessionLockV1Finished (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) id
            else
                state.SessionLock <- Some lock
                printfn "[session-lock] session locked (lock=%d)" id
        | Some W.ExtSessionLockManagerV1Request.Destroy -> retireObject client objectId
        | None -> ()
    | Some (SessionLockObj lock) ->
        match W.decodeExtSessionLockV1Request span (int opcode) with
        | Some (W.ExtSessionLockV1Request.GetLockSurface(id, surface, _output)) ->
            if state.SessionLock |> Option.exists (fun active -> obj.ReferenceEquals(active, lock)) then
                client.Objects <- client.Objects.Add(id, SessionLockSurfaceObj lock)
                (match client.Objects.TryFind surface with Some (Surface surf) -> lock.LockSurface <- Some surf | _ -> ())
                client.SendOffset <- client.SendOffset + W.encodeExtSessionLockSurfaceV1Configure (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) id 1u (uint32 state.ScreenWidth) (uint32 state.ScreenHeight)
        | Some W.ExtSessionLockV1Request.UnlockAndDestroy ->
            if lock.LockedSent && (state.SessionLock |> Option.exists (fun active -> obj.ReferenceEquals(active, lock))) then
                state.SessionLock <- None
                printfn "[session-lock] session unlocked"
            retireObject client objectId
        | Some W.ExtSessionLockV1Request.Destroy ->
            retireObject client objectId
        | None -> ()
    | Some (SessionLockSurfaceObj lock) ->
        match W.decodeExtSessionLockSurfaceV1Request span (int opcode) with
        | Some (W.ExtSessionLockSurfaceV1Request.AckConfigure _) -> ()
        | Some W.ExtSessionLockSurfaceV1Request.Destroy ->
            lock.LockSurface <- None
            retireObject client objectId
        | None -> ()
    | _ -> ()

/// Per-frame: once the lock surface has committed a buffer, tell the client it's `locked`.
/// Returns the client written to (caller flushes — runs outside message dispatch).
let reconcile (state: CompositorState) (presentedLock: WlSessionLock option) : Client list =
    match state.SessionLock, presentedLock with
    | Some lock, Some presented when obj.ReferenceEquals(lock, presented) && not lock.LockedSent ->
        match lock.LockSurface with
        | Some surf when surf.Current.Buffer.IsSome ->
            surf.Mapped <- true  // so sendFrameCallbacks drives swaylock's rendering
            match state.Clients |> List.tryFind (fun c -> c.Fd = lock.OwnerClientFd) with
            | Some c ->
                c.SendOffset <- c.SendOffset + W.encodeExtSessionLockV1Locked (System.Span<byte>(c.SendBuffer, c.SendOffset, c.SendBuffer.Length - c.SendOffset)) lock.Id
                lock.LockedSent <- true
                printfn "[session-lock] sent locked"
                [c]
            | None -> []
        | _ -> []
    | _ -> []

let register (state: CompositorState) = state.SessionLockDispatch <- dispatch
