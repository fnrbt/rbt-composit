/// Composit.Desktop.ForeignToplevel
///
/// wlr foreign-toplevel-management (zwlr_foreign_toplevel_management_v1): lets taskbars/
/// panels enumerate and control open toplevels. The compositor exposes one handle per
/// (manager-client, toplevel) and pushes title/app_id/state/done as windows appear,
/// change focus/title, and close.
///
/// `reconcile` (called from the main loop each frame) diffs the manager clients' handles
/// against the current mapped toplevels and emits the needed events; it returns the
/// clients it wrote to so the caller can flush them. Requests (activate/close/…) are
/// dispatched via CompositorState.ForeignToplevelDispatch (set by `register`); activate
/// defers focus through CompositorState.PendingActivation (same pattern as xdg-activation).
module Composit.Desktop.ForeignToplevel

open Composit.Compositor

// zwlr_foreign_toplevel_handle_v1.state enum: maximized=0, minimized=1, activated=2, fullscreen=3
let private STATE_MINIMIZED = 1u
let private STATE_ACTIVATED = 2u

let private managerId (client: Client) =
    client.Objects |> Map.toSeq |> Seq.tryPick (fun (id, o) -> match o with ForeignToplevelManager -> Some id | _ -> None)

let private handlesOf (client: Client) =
    client.Objects |> Map.toSeq |> Seq.choose (fun (_, o) -> match o with ForeignToplevelHandleObj h -> Some h | _ -> None) |> Seq.toList

let private isActivated (state: CompositorState) (tl: XdgToplevel) =
    match state.FocusedSurface with
    | Some fs -> obj.ReferenceEquals(fs, tl.XdgSurface.Surface)
    | None -> false

let private stateArray minimized activated =
    if minimized then [| STATE_MINIMIZED |]
    elif activated then [| STATE_ACTIVATED |]
    else [||]

/// Per-frame reconcile: emit toplevel/title/app_id/state/done for new windows, title/state
/// updates on change, and closed for gone windows. Returns clients to flush.
let reconcile (state: CompositorState) : Client list =
    let touched = System.Collections.Generic.HashSet<Client>(HashIdentity.Reference)
    let mapped = state.Toplevels |> List.filter (fun tl -> tl.XdgSurface.Surface.Mapped)
    for client in state.Clients do
        match managerId client with
        | None -> ()
        | Some mgrId ->
            let handles = handlesOf client
            // New toplevels → create a handle and announce it.
            for tl in mapped do
                if not (handles |> List.exists (fun h -> h.ToplevelUid = tl.Uid)) then
                    let hid = client.NextServerId
                    client.NextServerId <- client.NextServerId + 1u
                    let minimized = CompositorState.isMinimized state tl
                    let activated = not minimized && isActivated state tl
                    let h = { Id = hid; ToplevelUid = tl.Uid; LastTitle = tl.Title; LastActivated = activated; LastMinimized = minimized }
                    client.Objects <- client.Objects.Add(hid, ForeignToplevelHandleObj h)
                    let mutable off = client.SendOffset
                    off <- Events.foreignToplevelManagerToplevel client.SendBuffer off mgrId hid
                    off <- Events.foreignToplevelHandleTitle client.SendBuffer off hid tl.Title
                    off <- Events.foreignToplevelHandleAppId client.SendBuffer off hid tl.AppId
                    off <- Events.foreignToplevelHandleState client.SendBuffer off hid (stateArray minimized activated)
                    off <- Events.foreignToplevelHandleDone client.SendBuffer off hid
                    client.SendOffset <- off
                    touched.Add client |> ignore
            // Existing handles → push title/state changes, or close if the toplevel is gone.
            for h in handles do
                match mapped |> List.tryFind (fun tl -> tl.Uid = h.ToplevelUid) with
                | Some tl ->
                    let minimized = CompositorState.isMinimized state tl
                    let activated = not minimized && isActivated state tl
                    let mutable off = client.SendOffset
                    let mutable changed = false
                    if tl.Title <> h.LastTitle then
                        off <- Events.foreignToplevelHandleTitle client.SendBuffer off h.Id tl.Title
                        h.LastTitle <- tl.Title; changed <- true
                    if activated <> h.LastActivated || minimized <> h.LastMinimized then
                        off <- Events.foreignToplevelHandleState client.SendBuffer off h.Id (stateArray minimized activated)
                        h.LastActivated <- activated
                        h.LastMinimized <- minimized
                        changed <- true
                    if changed then
                        off <- Events.foreignToplevelHandleDone client.SendBuffer off h.Id
                        client.SendOffset <- off
                        touched.Add client |> ignore
                | None ->
                    client.SendOffset <- Events.foreignToplevelHandleClosed client.SendBuffer client.SendOffset h.Id
                    client.Objects <- client.Objects.Remove(h.Id)
                    touched.Add client |> ignore
    List.ofSeq touched

/// Ask the selected toplevel's window system to close it.
let private requestClose (state: CompositorState) (toplevelUid: int) =
    match state.Toplevels |> List.tryFind (fun tl -> tl.Uid = toplevelUid) with
    | Some tl when tl.Id = 0u -> state.OnXwaylandClose tl.Uid
    | Some tl ->
        let owner =
            state.Clients |> List.tryFind (fun c ->
                match c.Objects.TryFind tl.Id with
                | Some (XdgToplevelObj t) -> obj.ReferenceEquals(t, tl)
                | _ -> false)
        match owner with
        | Some c -> sendToplevelClose c tl
        | None -> ()
    | None -> ()

/// Dispatch foreign-toplevel-management requests.
let private foreignDispatch (client: Client) (state: CompositorState) (objectId: uint32) (opcode: uint16) (payload: byte[]) (off: int) =
    let span = System.ReadOnlySpan<byte>(payload, off, payload.Length - off)
    match client.Objects.TryFind objectId with
    | Some ForeignToplevelManager ->
        match Rbt.Wayland.WlProtocol.decodeZwlrForeignToplevelManagerV1Request span (int opcode) with
        | Some Rbt.Wayland.WlProtocol.ZwlrForeignToplevelManagerV1Request.Stop ->
            // acknowledge with `finished` and stop tracking this manager + its handles
            // (clients like wlrctl block until they receive `finished`).
            client.SendOffset <- Events.foreignToplevelManagerFinished client.SendBuffer client.SendOffset objectId
            client.Objects <-
                client.Objects
                |> Map.filter (fun _ o -> match o with ForeignToplevelManager | ForeignToplevelHandleObj _ -> false | _ -> true)
        | None -> ()
    | Some (ForeignToplevelHandleObj h) ->
        match Rbt.Wayland.WlProtocol.decodeZwlrForeignToplevelHandleV1Request span (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.ZwlrForeignToplevelHandleV1Request.Activate _seat) ->  // focus (deferred to main loop)
            match state.Toplevels |> List.tryFind (fun tl -> tl.Uid = h.ToplevelUid) with
            | Some tl -> printfn "[foreign-toplevel] activate uid=%d" h.ToplevelUid; state.PendingActivation <- Some tl.XdgSurface.Surface
            | None -> ()
        | Some Rbt.Wayland.WlProtocol.ZwlrForeignToplevelHandleV1Request.Close -> printfn "[foreign-toplevel] close uid=%d" h.ToplevelUid; requestClose state h.ToplevelUid
        | Some Rbt.Wayland.WlProtocol.ZwlrForeignToplevelHandleV1Request.Destroy -> client.Objects <- client.Objects.Remove(objectId)
        | Some _ | None -> ()  // max/min/fullscreen/rectangle: not yet implemented
    | _ -> ()

let register (state: CompositorState) =
    state.ForeignToplevelDispatch <- foreignDispatch
    // On manager bind, run a reconcile so the new manager's handles are emitted
    // synchronously within the bind roundtrip (processClientData flushes them as the
    // bind response, before the client's sync callback). Ongoing changes use the
    // per-frame reconcile.
    state.ForeignToplevelSync <- (fun st -> reconcile st |> ignore)
