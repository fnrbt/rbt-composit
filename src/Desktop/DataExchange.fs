/// Composit.Desktop.DataExchange
///
/// Owns all desktop data-exchange policy: clipboard / primary-selection, the
/// drag-and-drop session lifecycle, dnd action negotiation, and fd forwarding.
/// Composit.Compositor keeps only the wire encoders (Events) and the protocol
/// dispatcher, which delegates data_device(_manager)/data_source/data_offer
/// requests here through CompositorState.DataDispatch (registered via `register`).
///
/// Functions driven from the main loop that emit events return the list of
/// clients whose send buffers were written to, so the caller can flush them.
module Composit.Desktop.DataExchange

open System.Runtime.InteropServices
open Composit.Compositor
open Composit.Compositor.Wire

module WP = Rbt.Wayland.WlProtocol

module private Native =
    [<DllImport("libc")>]
    extern int close(int fd)
    [<DllImport("libc", SetLastError = true)>]
    extern int pipe(int[] fds)
    [<DllImport("libc", SetLastError = true, EntryPoint = "read")>]
    extern int64 readFd(int fd, byte[] buf, unativeint count)
    [<DllImport("libc", SetLastError = true, EntryPoint = "write")>]
    extern int64 writeFd(int fd, byte[] buf, unativeint count)
    [<DllImport("libc", SetLastError = true)>]
    extern int fcntl(int fd, int cmd, int arg)

// --- Clipboard bridge (browser ↔ remote desktop) -------------------------------
// Selection text is piped to the web client (desktop→browser); browser text is
// offered to apps via a synthetic selection source (browser→desktop).

/// Push captured selection text to the web client. Set by the entry point.
let mutable onClipboardText: string -> unit = ignore

let private textMimes = [ "text/plain;charset=utf-8"; "text/plain"; "UTF8_STRING"; "STRING"; "TEXT" ]
/// Browser-injected selection sources: source id -> utf8 bytes.
let private internalClipboard = System.Collections.Generic.Dictionary<uint32, byte[]>()
let mutable private nextInternalId = 0xFF000000u

[<Literal>]
let private F_SETFL = 4
[<Literal>]
let private O_NONBLOCK = 0x800

let private writeAllFd (fd: int) (bytes: byte[]) =
    let mutable off = 0
    while off < bytes.Length do
        let chunk = if off = 0 then bytes else bytes.[off..]
        let n = int (Native.writeFd(fd, chunk, unativeint (bytes.Length - off)))
        if n <= 0 then off <- bytes.Length else off <- off + n

/// Forward a receive() to the data source's owner via the right `send` event: a normal
/// wl_data_source, or a zwlr_data_control_source if the source came from a data-control
/// client. Takes ownership of `fd` (queued for SCM_RIGHTS, else closed). A
/// browser-injected source has its bytes written directly.
let private forwardReceive (state: CompositorState) (source: WlDataSource) (mimeType: string) (fd: int) =
    if source.OwnerClientFd < 0 then
        match internalClipboard.TryGetValue source.Id with
        | true, bytes -> writeAllFd fd bytes
        | _ -> ()
        Native.close fd |> ignore
    else
        match state.Clients |> List.tryFind (fun c -> c.Fd = source.OwnerClientFd) with
        | Some owner ->
            match owner.Objects.TryFind source.Id with
            | Some (DataControlSourceObj live) when obj.ReferenceEquals(live, source) ->
                owner.SendOffset <- owner.SendOffset + WP.encodeZwlrDataControlSourceV1Send (System.Span<byte>(owner.SendBuffer, owner.SendOffset, owner.SendBuffer.Length - owner.SendOffset)) source.Id mimeType fd
                owner.FdsToSend.Enqueue(fd)
            | Some (DataSourceObj live) when obj.ReferenceEquals(live, source) ->
                owner.SendOffset <- Events.dataSourceSend owner.SendBuffer owner.SendOffset source.Id mimeType
                owner.FdsToSend.Enqueue(fd)
            | _ -> Native.close fd |> ignore
        | None -> Native.close fd |> ignore

type private ClipCapture =
    { Fd: int
      Acc: System.Collections.Generic.List<byte>
      mutable Frames: int }

let private captures = System.Collections.Generic.List<ClipCapture>()

/// Start reading the current selection's text into a pipe (desktop→browser).
/// Skips non-text selections and our own browser-injected source.
let private captureSelection (state: CompositorState) (source: WlDataSource) =
    if source.OwnerClientFd >= 0 then
        match source.MimeTypes |> List.tryFind (fun m -> List.contains m textMimes) with
        | None -> ()
        | Some mime ->
            let fds = Array.zeroCreate<int> 2
            if Native.pipe fds = 0 then
                let rd, wr = fds.[0], fds.[1]
                Native.fcntl(rd, F_SETFL, O_NONBLOCK) |> ignore
                forwardReceive state source mime wr   // owner writes to wr; flush closes our wr copy
                captures.Add { Fd = rd; Acc = System.Collections.Generic.List<byte>(); Frames = 0 }

/// Drain in-progress captures; emit text via onClipboardText on EOF. Per frame.
let pumpCaptures () =
    if captures.Count > 0 then
        let buf = Array.zeroCreate<byte> 8192
        let mutable i = 0
        while i < captures.Count do
            let c = captures.[i]
            c.Frames <- c.Frames + 1
            let n = int (Native.readFd(c.Fd, buf, 8192un))
            if n > 0 then
                for k in 0 .. n - 1 do c.Acc.Add buf.[k]
                i <- i + 1
            elif n = 0 then
                Native.close c.Fd |> ignore
                captures.RemoveAt i
                (try onClipboardText (System.Text.Encoding.UTF8.GetString(c.Acc.ToArray())) with _ -> ())
            elif c.Frames > 300 then          // ~5s safety: drop a stalled capture
                Native.close c.Fd |> ignore
                captures.RemoveAt i
            else
                i <- i + 1

/// dnd action bitmask values (wl_data_device_manager.dnd_action enum).
module DndAction =
    let none = 0u
    let copy = 1u
    let move = 2u
    let ask = 4u

/// Negotiate the dnd action from the source's offered actions, the destination's
/// supported actions, and the destination's preferred action: prefer the dest's
/// preference when both support it, else copy > move > ask; 0 if no overlap.
let negotiateDndAction (sourceActions: uint32) (destActions: uint32) (preferred: uint32) =
    let available = sourceActions &&& destActions
    if available = 0u then DndAction.none
    elif available &&& preferred <> 0u then preferred
    elif available &&& DndAction.copy <> 0u then DndAction.copy
    elif available &&& DndAction.move <> 0u then DndAction.move
    else DndAction.ask

/// Find a connected client by its fd.
let private clientByFd (state: CompositorState) fd =
    if fd < 0 then None
    else state.Clients |> List.tryFind (fun c -> c.Fd = fd)

/// Find a client's wl_data_device object, if it created one.
let private findDataDevice (client: Client) =
    client.Objects
    |> Map.toSeq
    |> Seq.tryPick (fun (_, o) -> match o with DataDeviceObj d -> Some d | _ -> None)

/// Find a client's primary-selection device object, if it created one.
let private findPrimaryDevice (client: Client) =
    client.Objects
    |> Map.toSeq
    |> Seq.tryPick (fun (_, o) -> match o with PrimarySelectionDeviceObj d -> Some d | _ -> None)

// ============================================================================
// Clipboard / primary-selection offer delivery
// ============================================================================

let private selectionOfferCapacity (source: WlDataSource) =
    24 + (source.MimeTypes |> List.sumBy (fun mime -> 15 + System.Text.Encoding.UTF8.GetMaxByteCount mime.Length))

let private sendDeviceSelection (client: Client) (device: WlDataDevice) selection =
    match selection with
    | None ->
        ensureEventCapacity client 12
        client.SendOffset <- Events.dataDeviceSelection client.SendBuffer client.SendOffset device.Id 0u
    | Some (source: WlDataSource) ->
        ensureEventCapacity client (selectionOfferCapacity source)
        let offerId = client.NextServerId
        client.NextServerId <- client.NextServerId + 1u
        let offer =
            { WlDataOffer.Id = offerId
              Source = Some source
              IsDrag = false
              Accepted = None
              DestActions = 0u
              PreferredAction = 0u }
        client.Objects <- client.Objects.Add(offerId, DataOfferObj offer)
        let mutable off = Events.dataDeviceDataOffer client.SendBuffer client.SendOffset device.Id offerId
        for mime in source.MimeTypes do
            off <- Events.dataOfferOffer client.SendBuffer off offerId mime
        client.SendOffset <- Events.dataDeviceSelection client.SendBuffer off device.Id offerId

/// Send the current selection, including a null selection, to all of the client's devices.
let sendSelectionOffer (client: Client) (state: CompositorState) =
    if state.SessionLock.IsNone then
        for KeyValue(_, resource) in client.Objects do
            match resource with
            | DataDeviceObj device -> sendDeviceSelection client device state.CurrentSelection
            | _ -> ()

let private focusedClient (state: CompositorState) =
    if state.SessionLock.IsSome then None
    else state.FocusedSurface |> Option.bind (findClientForSurface state.Clients)

/// Send the current primary selection to a client as a fresh primary offer.
let sendPrimarySelectionOffer (client: Client) (state: CompositorState) =
    match state.CurrentPrimarySelection with
    | None -> ()
    | Some source ->
        match findPrimaryDevice client with
        | None -> ()
        | Some dev ->
            let offerId = client.NextServerId
            client.NextServerId <- client.NextServerId + 1u
            let offer = { WlPrimarySelectionOffer.Id = offerId; Source = Some source }
            client.Objects <- client.Objects.Add(offerId, PrimarySelectionOfferObj offer)

            let mutable off = client.SendOffset
            off <- Events.primarySelectionDeviceDataOffer client.SendBuffer off dev.Id offerId
            for mime in source.MimeTypes do
                off <- Events.primarySelectionOfferOffer client.SendBuffer off offerId mime
            off <- Events.primarySelectionDeviceSelection client.SendBuffer off dev.Id offerId
            client.SendOffset <- off
            printfn "[primary-selection] Sent selection offer to client fd=%d, %d mime types" client.Fd source.MimeTypes.Length

// ============================================================================
// Drag-and-drop session driving (called from the pointer main loop)
// ============================================================================

/// True if a drag is in progress and has not yet been dropped. While this
/// holds, the main loop routes pointer events to the data device instead of
/// the surface under the cursor (the source holds an implicit grab).
let isDragGrabbing (state: CompositorState) =
    match state.ActiveDrag with
    | Some d -> not d.Dropped
    | None -> false

let private toFixed (v: int) = v <<< 8  // pixels -> wl_fixed 24.8

/// Send wl_data_device.leave to the client that currently holds the drag offer.
let private leaveCurrentTarget (state: CompositorState) (drag: DragSession) (touched: System.Collections.Generic.List<Client>) =
    match clientByFd state drag.CurrentTargetFd with
    | Some oldc ->
        match findDataDevice oldc with
        | Some dev ->
            oldc.SendOffset <- Events.dataDeviceLeave oldc.SendBuffer oldc.SendOffset dev.Id
            touched.Add oldc
        | None -> ()
    | None -> ()
    drag.CurrentOffer <- None

/// Create a data_offer for a new target and send data_offer / offer / actions /
/// enter, establishing it as the current drag target.
let private enterTarget (state: CompositorState) (drag: DragSession)
                        (client: Client) (surface: WlSurface) (rx: int) (ry: int)
                        (touched: System.Collections.Generic.List<Client>) =
    match findDataDevice client with
    | Some dev ->
        let serial = CompositorState.nextSerial state
        let offerId = client.NextServerId
        client.NextServerId <- client.NextServerId + 1u
        let offer =
            { WlDataOffer.Id = offerId
              Source = drag.Source
              IsDrag = true
              Accepted = None
              DestActions = 0u
              PreferredAction = 0u }
        client.Objects <- client.Objects.Add(offerId, DataOfferObj offer)
        drag.CurrentOffer <- Some offer

        let mutable off = client.SendOffset
        off <- Events.dataDeviceDataOffer client.SendBuffer off dev.Id offerId
        match drag.Source with
        | Some src ->
            for mime in src.MimeTypes do
                off <- Events.dataOfferOffer client.SendBuffer off offerId mime
            if dev.Version >= 3u then
                off <- Events.dataOfferSourceActions client.SendBuffer off offerId src.Actions
            printfn "[dnd] enter target fd=%d devVer=%d sentSourceActions=%d mimes=%d" client.Fd dev.Version src.Actions src.MimeTypes.Length
        | None -> printfn "[dnd] enter target fd=%d devVer=%d (no source)" client.Fd dev.Version
        off <- Events.dataDeviceEnter client.SendBuffer off dev.Id serial surface.Id (toFixed rx) (toFixed ry) offerId
        client.SendOffset <- off
        touched.Add client
    | None -> ()

/// Drive an in-progress drag for the surface currently under the pointer.
/// `target` is the (client, surface, relX, relY) under the pointer, or None
/// when over no client surface. Returns clients that need flushing.
let dragMotion (state: CompositorState) (target: (Client * WlSurface * int * int) option) (timeMs: uint32) : Client list =
    match state.ActiveDrag with
    | None -> []
    | Some drag when drag.Dropped -> []
    | Some drag ->
        let touched = System.Collections.Generic.List<Client>()
        let newFd = match target with Some (c, _, _, _) -> c.Fd | None -> -1
        if newFd <> drag.CurrentTargetFd then
            // Target changed: leave the old one, enter the new one.
            if drag.CurrentTargetFd >= 0 then leaveCurrentTarget state drag touched
            drag.CurrentTargetFd <- newFd
            match target with
            | Some (client, surface, rx, ry) -> enterTarget state drag client surface rx ry touched
            | None -> ()
        else
            // Same target: forward motion.
            match target with
            | Some (client, _, rx, ry) ->
                match findDataDevice client with
                | Some dev ->
                    client.SendOffset <- Events.dataDeviceMotion client.SendBuffer client.SendOffset dev.Id timeMs (toFixed rx) (toFixed ry)
                    touched.Add client
                | None -> ()
            | None -> ()
        List.ofSeq touched

/// Notify the source (if any) that the drag was cancelled, and end the session.
let private cancelToSource (state: CompositorState) (drag: DragSession) (touched: System.Collections.Generic.List<Client>) =
    match drag.Source with
    | Some src ->
        match clientByFd state src.OwnerClientFd with
        | Some sc ->
            sc.SendOffset <- Events.dataSourceCancelled sc.SendBuffer sc.SendOffset src.Id
            touched.Add sc
        | None -> ()
        src.IsDrag <- false
    | None -> ()

/// Handle the pointer button release that ends a drag. If the current target
/// accepted a mime type, send drop (and dnd_drop_performed to a v3 source) and
/// keep the session alive until the destination calls finish; otherwise leave
/// the target and cancel the source. Returns clients that need flushing.
let dragDrop (state: CompositorState) (timeMs: uint32) : Client list =
    ignore timeMs
    match state.ActiveDrag with
    | None -> []
    | Some drag when drag.Dropped -> []
    | Some drag ->
        let touched = System.Collections.Generic.List<Client>()
        let targetClient = clientByFd state drag.CurrentTargetFd
        // A drop is valid when the destination signalled willingness, either by
        // accepting a mime type (v1) or by a non-none negotiated action (v3).
        let accepted =
            match drag.CurrentOffer with
            | Some o -> o.Accepted.IsSome || drag.SelectedAction <> 0u
            | None -> false
        printfn "[dnd] drop: targetFd=%d accepted=%b selectedAction=%d" drag.CurrentTargetFd accepted drag.SelectedAction
        match targetClient with
        | Some client when accepted ->
            // Commit a concrete action before the drop. If negotiation produced
            // none (e.g. the destination accepted the mime but never set actions),
            // fall back to copy/move from the source so the source will actually
            // transfer the data rather than treat the drop as cancelled.
            let srcActions = match drag.Source with Some s -> s.Actions | None -> 0u
            let finalAction =
                if drag.SelectedAction <> 0u then drag.SelectedAction
                elif srcActions &&& DndAction.copy <> 0u then DndAction.copy
                elif srcActions &&& DndAction.move <> 0u then DndAction.move
                else DndAction.copy
            drag.SelectedAction <- finalAction
            // Inform both sides of the committed action (v3).
            (match drag.CurrentOffer with
             | Some o when (match findDataDevice client with Some d -> d.Version >= 3u | None -> false) ->
                 client.SendOffset <- Events.dataOfferAction client.SendBuffer client.SendOffset o.Id finalAction
             | _ -> ())
            (match drag.Source with
             | Some src when src.Version >= 3u ->
                 match clientByFd state src.OwnerClientFd with
                 | Some sc -> sc.SendOffset <- Events.dataSourceAction sc.SendBuffer sc.SendOffset src.Id finalAction; touched.Add sc
                 | None -> ()
             | _ -> ())
            printfn "[dnd] drop committing action=%d" finalAction

            let destVersion =
                match findDataDevice client with
                | Some dev ->
                    let before = client.SendOffset
                    client.SendOffset <- Events.dataDeviceDrop client.SendBuffer client.SendOffset dev.Id
                    touched.Add client
                    printfn "[dnd] sent drop to fd=%d deviceId=%d off %d->%d" client.Fd dev.Id before client.SendOffset
                    dev.Version
                | None -> printfn "[dnd] DROP: no data device for fd=%d!" client.Fd; 1u
            // Tell a v3 source the drop happened.
            match drag.Source with
            | Some src when src.Version >= 3u ->
                match clientByFd state src.OwnerClientFd with
                | Some sc ->
                    sc.SendOffset <- Events.dataSourceDndDropPerformed sc.SendBuffer sc.SendOffset src.Id
                    touched.Add sc
                | None -> ()
            | _ -> ()
            drag.Dropped <- true
            // A v3 destination will call wl_data_offer.finish, which ends the
            // session. A pre-v3 destination never will, so end it now — the
            // offer object persists in the destination's object map, so a
            // pending receive() still forwards to the source.
            if destVersion < 3u then
                drag.Source |> Option.iter (fun s -> s.IsDrag <- false)
                state.ActiveDrag <- None
        | _ ->
            // No target, or the destination rejected the data: cancel.
            match targetClient with
            | Some client ->
                match findDataDevice client with
                | Some dev ->
                    client.SendOffset <- Events.dataDeviceLeave client.SendBuffer client.SendOffset dev.Id
                    touched.Add client
                | None -> ()
            | None -> ()
            cancelToSource state drag touched
            state.ActiveDrag <- None
        List.ofSeq touched

/// Tear down any active drag (e.g. on client disconnect). Notifies the source
/// it was cancelled and the current target it should leave.
let cancelDrag (state: CompositorState) : Client list =
    match state.ActiveDrag with
    | None -> []
    | Some drag ->
        let touched = System.Collections.Generic.List<Client>()
        leaveCurrentTarget state drag touched
        if not drag.Dropped then cancelToSource state drag touched
        state.ActiveDrag <- None
        List.ofSeq touched

// ============================================================================
// Protocol request handlers (registered via CompositorState.DataDispatch).
// The compositor's dispatcher delegates data_device(_manager)/data_source/
// data_offer requests here; these own all the data-exchange policy.
// ============================================================================

/// wl_data_device_manager.create_data_source (opcode 0)
let private createDataSource (client: Client) (state: CompositorState) objectId (sourceId: uint32) =
    let managerVersion =
        match client.Objects.TryFind objectId with
        | Some (DataDeviceManager v) -> v
        | _ -> 1u
    let source = { WlDataSource.Id = sourceId; MimeTypes = []; OwnerClientFd = client.Fd; Version = managerVersion; Actions = 0u; IsDrag = false }
    client.Objects <- client.Objects.Add(sourceId, DataSourceObj source)

/// wl_data_device_manager.get_data_device (opcode 1)
let private getDataDevice (client: Client) (state: CompositorState) objectId (deviceId: uint32) (seatId: uint32) =
    let managerVersion =
        match client.Objects.TryFind objectId with
        | Some (DataDeviceManager v) -> v
        | _ -> 1u
    match client.Objects.TryFind seatId with
    | Some (SeatObj seat) ->
        let device = { WlDataDevice.Id = deviceId; Seat = seat; Version = managerVersion }
        client.Objects <- client.Objects.Add(deviceId, DataDeviceObj device)
        match focusedClient state with
        | Some focused when obj.ReferenceEquals(focused, client) -> sendDeviceSelection client device state.CurrentSelection
        | _ -> ()
    | _ -> printfn "[proto] Seat %d not found" seatId

/// wl_data_source.offer (opcode 0)
let private sourceOffer (client: Client) (state: CompositorState) objectId (mimeType: string) =
    match client.Objects.TryFind objectId with
    | Some (DataSourceObj source) -> source.MimeTypes <- mimeType :: source.MimeTypes
    | _ -> ()

/// wl_data_source.set_actions (opcode 2, v3)
let private sourceSetActions (client: Client) (state: CompositorState) objectId (actions: uint32) =
    match client.Objects.TryFind objectId with
    | Some (DataSourceObj source) -> source.Actions <- actions
    | _ -> ()

/// Send the current (regular) selection to one data-control device as a fresh offer.
let private sendDcSelectionTo (client: Client) (deviceId: uint32) (state: CompositorState) =
    match state.CurrentSelection with
    | Some source ->
        ensureEventCapacity client (selectionOfferCapacity source)
        let offerId = client.NextServerId
        client.NextServerId <- client.NextServerId + 1u
        client.Objects <- client.Objects.Add(offerId, DataControlOfferObj source)
        client.SendOffset <- client.SendOffset + WP.encodeZwlrDataControlDeviceV1DataOffer (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) deviceId offerId
        for mime in source.MimeTypes do
            client.SendOffset <- client.SendOffset + WP.encodeZwlrDataControlOfferV1Offer (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) offerId mime
        client.SendOffset <- client.SendOffset + WP.encodeZwlrDataControlDeviceV1Selection (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) deviceId offerId
    | None ->
        ensureEventCapacity client 12
        client.SendOffset <- client.SendOffset + WP.encodeZwlrDataControlDeviceV1Selection (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) deviceId 0u

/// Notify every data-control device of a (regular) selection change — the "watch". Writes
/// to other clients' buffers; the per-message cross-client flush delivers them.
let private notifyDataControl (state: CompositorState) =
    for c in state.Clients do
        for KeyValue(id, resource) in c.Objects do
            match resource with
            | DataControlDeviceObj -> sendDcSelectionTo c id state
            | _ -> ()

let private updateSelection (state: CompositorState) selection =
    let changed =
        match state.CurrentSelection, selection with
        | Some previous, Some next -> not (obj.ReferenceEquals(previous, next))
        | None, None -> false
        | _ -> true
    if changed then
        state.CurrentSelection <- selection
        match focusedClient state with
        | Some client -> sendSelectionOffer client state
        | None -> ()
        notifyDataControl state
    changed

let private destroySelectionSource (client: Client) (state: CompositorState) (source: WlDataSource) objectId =
    retireObject client objectId
    if state.CurrentSelection |> Option.exists (fun current -> obj.ReferenceEquals(current, source)) then
        updateSelection state None |> ignore

/// Clear a departed owner's selection and queue the notification to surviving clients.
let selectionOwnerDisconnected (state: CompositorState) fd =
    match state.CurrentSelection with
    | Some source when source.OwnerClientFd = fd -> updateSelection state None
    | _ -> false

/// Set the Wayland selection from external (browser) text so apps can paste it
/// (browser→desktop). Backed by a synthetic source whose bytes we serve directly.
let setExternalClipboard (state: CompositorState) (text: string) =
    internalClipboard.Clear()
    let id = nextInternalId
    nextInternalId <- nextInternalId + 1u
    internalClipboard.[id] <- System.Text.Encoding.UTF8.GetBytes text
    let src =
        { WlDataSource.Id = id; MimeTypes = textMimes; OwnerClientFd = -1
          Version = 3u; Actions = 0u; IsDrag = false }
    updateSelection state (Some src) |> ignore

let private setSelection (client: Client) (state: CompositorState) (source: uint32 option) =
    match source with
    | None -> updateSelection state None |> ignore
    | Some sourceId ->
        match client.Objects.TryFind sourceId with
        | Some (DataSourceObj src) ->
            if updateSelection state (Some src) then captureSelection state src
        | _ -> ()

/// wl_data_offer.receive (opcode 1) - fd comes from client; forward to the source.
let private offerReceive (client: Client) (state: CompositorState) objectId (mimeType: string) fd =
    match client.Objects.TryFind objectId with
    | Some (DataOfferObj offer) ->
        match offer.Source with
        | Some source -> forwardReceive state source mimeType fd
        | None -> Native.close fd |> ignore
    | _ -> Native.close fd |> ignore

/// wl_data_device.start_drag (opcode 0): source(nullable), origin, icon(nullable), serial
let private startDrag (client: Client) (state: CompositorState) (sourceId: uint32 option) (originId: uint32) (iconId: uint32 option) (serial: uint32) =
    printfn "[dnd] start_drag source=%A origin=%d icon=%A serial=%d" sourceId originId iconId serial
    let source = sourceId |> Option.bind (fun id -> match client.Objects.TryFind id with Some (DataSourceObj s) -> Some s | _ -> None)
    let origin = match client.Objects.TryFind originId with Some (Surface s) -> Some s | _ -> None
    let icon = iconId |> Option.bind (fun id -> match client.Objects.TryFind id with Some (Surface s) -> Some s | _ -> None)
    match origin with
    | Some originSurface ->
        source |> Option.iter (fun s -> s.IsDrag <- true)
        icon |> Option.iter (fun s -> s.Role <- Some "dnd-icon")
        state.ActiveDrag <- Some {
            Source = source; Origin = originSurface; Icon = icon; Serial = serial
            CurrentTargetFd = -1; CurrentOffer = None; SelectedAction = 0u; Dropped = false }
    | None -> printfn "[dnd] start_drag: origin surface %d not found" originId

/// wl_data_offer.accept (opcode 0): serial, mime_type (nullable)
let private offerAccept (client: Client) (state: CompositorState) objectId (mime: string option) =
    match client.Objects.TryFind objectId with
    | Some (DataOfferObj offer) when offer.IsDrag ->
        offer.Accepted <- match mime with Some m when m <> "" -> Some m | _ -> None
        match offer.Source with
        | Some source ->
            match clientByFd state source.OwnerClientFd with
            | Some sc -> sc.SendOffset <- Events.dataSourceTarget sc.SendBuffer sc.SendOffset source.Id offer.Accepted
            | None -> ()
        | None -> ()
    | _ -> ()

/// wl_data_offer.set_actions (opcode 4, v3): dnd_actions, preferred_action
let private offerSetActions (client: Client) (state: CompositorState) objectId (actions: uint32) (preferred: uint32) =
    match client.Objects.TryFind objectId with
    | Some (DataOfferObj offer) when offer.IsDrag ->
        offer.DestActions <- actions
        offer.PreferredAction <- preferred
        let srcActions = match offer.Source with Some s -> s.Actions | None -> 0u
        let chosen = negotiateDndAction srcActions actions preferred
        match state.ActiveDrag with Some d -> d.SelectedAction <- chosen | None -> ()
        client.SendOffset <- Events.dataOfferAction client.SendBuffer client.SendOffset offer.Id chosen
        match offer.Source with
        | Some source when source.Version >= 3u ->
            match clientByFd state source.OwnerClientFd with
            | Some sc -> sc.SendOffset <- Events.dataSourceAction sc.SendBuffer sc.SendOffset source.Id chosen
            | None -> ()
        | _ -> ()
    | _ -> ()

/// wl_data_offer.finish (opcode 3, v3)
let private offerFinish (client: Client) (state: CompositorState) objectId =
    match client.Objects.TryFind objectId with
    | Some (DataOfferObj offer) when offer.IsDrag ->
        match offer.Source with
        | Some source when source.Version >= 3u ->
            match clientByFd state source.OwnerClientFd with
            | Some sc -> sc.SendOffset <- Events.dataSourceDndFinished sc.SendBuffer sc.SendOffset source.Id
            | None -> ()
        | _ -> ()
        match state.ActiveDrag with
        | Some d -> d.Source |> Option.iter (fun s -> s.IsDrag <- false)
        | None -> ()
        state.ActiveDrag <- None
    | _ -> ()

// --- primary selection (zwp_primary_selection_v1) ---

/// zwp_primary_selection_device_manager_v1.create_source (opcode 0)
let private primaryCreateSource (client: Client) (state: CompositorState) objectId (sourceId: uint32) =
    let source = { WlPrimarySelectionSource.Id = sourceId; MimeTypes = []; OwnerClientFd = client.Fd }
    client.Objects <- client.Objects.Add(sourceId, PrimarySelectionSourceObj source)

/// zwp_primary_selection_device_manager_v1.get_device (opcode 1)
let private primaryGetDevice (client: Client) (state: CompositorState) objectId (deviceId: uint32) (seatId: uint32) =
    match client.Objects.TryFind seatId with
    | Some (SeatObj seat) ->
        let device = { WlPrimarySelectionDevice.Id = deviceId; Seat = seat; Selection = None }
        client.Objects <- client.Objects.Add(deviceId, PrimarySelectionDeviceObj device)
    | _ -> printfn "[primary-selection] Seat %d not found" seatId

/// zwp_primary_selection_source_v1.offer (opcode 0)
let private primarySourceOffer (client: Client) (state: CompositorState) objectId (mimeType: string) =
    match client.Objects.TryFind objectId with
    | Some (PrimarySelectionSourceObj source) -> source.MimeTypes <- mimeType :: source.MimeTypes
    | _ -> ()

/// zwp_primary_selection_device_v1.set_selection (opcode 0)
let private primarySetSelection (client: Client) (state: CompositorState) objectId (source: uint32 option) =
    match client.Objects.TryFind objectId with
    | Some (PrimarySelectionDeviceObj device) ->
        match source with
        | None ->
            device.Selection <- None
            state.CurrentPrimarySelection <- None
        | Some sourceId ->
            match client.Objects.TryFind sourceId with
            | Some (PrimarySelectionSourceObj src) ->
                device.Selection <- Some src
                state.CurrentPrimarySelection <- Some src
                printfn "[primary-selection] Selection set, mime types: %A" src.MimeTypes
            | _ -> ()
    | _ -> ()

/// zwp_primary_selection_offer_v1.receive (opcode 0) - forward fd to the source.
let private primaryOfferReceive (client: Client) (state: CompositorState) objectId (mimeType: string) fd =
    printfn "[primary-selection] offer.receive mime=%s fd=%d" mimeType fd
    match client.Objects.TryFind objectId with
    | Some (PrimarySelectionOfferObj offer) ->
        match offer.Source with
        | Some source ->
            match clientByFd state source.OwnerClientFd with
            | Some sourceClient ->
                printfn "[primary-selection] Forwarding to source client fd=%d" sourceClient.Fd
                sourceClient.SendOffset <- Events.primarySelectionSourceSend sourceClient.SendBuffer sourceClient.SendOffset source.Id mimeType
                sourceClient.FdsToSend.Enqueue(fd)
            | None -> printfn "[primary-selection] Source client not found"; Native.close fd |> ignore
        | None -> printfn "[primary-selection] Offer has no source"; Native.close fd |> ignore
    | _ -> printfn "[primary-selection] Offer not found"; Native.close fd |> ignore

// --- wlr data-control (clipboard managers, focus-independent) ---

let private dcCreateDataSource (client: Client) (state: CompositorState) (id: uint32) =
    let source = { WlDataSource.Id = id; MimeTypes = []; OwnerClientFd = client.Fd; Version = 1u; Actions = 0u; IsDrag = false }
    client.Objects <- client.Objects.Add(id, DataControlSourceObj source)

let private dcSourceOffer (client: Client) objectId (mimeType: string) =
    match client.Objects.TryFind objectId with
    | Some (DataControlSourceObj source) -> source.MimeTypes <- mimeType :: source.MimeTypes
    | _ -> ()

let private dcSetSelection (client: Client) (state: CompositorState) (source: uint32 option) =
    match source with
    | None -> updateSelection state None |> ignore
    | Some id ->
        match client.Objects.TryFind id with
        | Some (DataControlSourceObj src) ->
            if updateSelection state (Some src) then captureSelection state src
        | _ -> ()

let private dcOfferReceive (client: Client) (state: CompositorState) objectId (mimeType: string) fd =
    match client.Objects.TryFind objectId with
    | Some (DataControlOfferObj source) -> forwardReceive state source mimeType fd
    | _ -> Native.close fd |> ignore

/// Dispatch a data_device(_manager)/data_source/data_offer, primary-selection, or
/// data-control request. Registered into CompositorState.DataDispatch.
let private dataDispatch (client: Client) (state: CompositorState) (objectId: uint32) (opcode: uint16) (payload: byte[]) (off: int) =
    match client.Objects.TryFind objectId with
    | Some (DataDeviceManager _) ->
        match Rbt.Wayland.WlProtocol.decodeWlDataDeviceManagerRequest (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.WlDataDeviceManagerRequest.CreateDataSource id) -> createDataSource client state objectId id
        | Some (Rbt.Wayland.WlProtocol.WlDataDeviceManagerRequest.GetDataDevice(id, seat)) -> getDataDevice client state objectId id seat
        | None -> ()
    | Some (DataDeviceObj _) ->
        // requests decoded by the XML-generated Rbt.Wayland.WlProtocol
        match Rbt.Wayland.WlProtocol.decodeWlDataDeviceRequest (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.WlDataDeviceRequest.StartDrag(source, origin, icon, serial)) -> startDrag client state source origin icon serial
        | Some (Rbt.Wayland.WlProtocol.WlDataDeviceRequest.SetSelection(source, _serial)) -> setSelection client state source
        | Some Rbt.Wayland.WlProtocol.WlDataDeviceRequest.Release -> retireObject client objectId
        | None -> ()
    | Some (DataSourceObj source) ->
        match Rbt.Wayland.WlProtocol.decodeWlDataSourceRequest (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.WlDataSourceRequest.Offer mime) -> sourceOffer client state objectId mime
        | Some (Rbt.Wayland.WlProtocol.WlDataSourceRequest.SetActions actions) -> sourceSetActions client state objectId actions
        | Some Rbt.Wayland.WlProtocol.WlDataSourceRequest.Destroy -> destroySelectionSource client state source objectId
        | None -> ()
    | Some (DataOfferObj _) ->
        match Rbt.Wayland.WlProtocol.decodeWlDataOfferRequest (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.WlDataOfferRequest.Accept(_serial, mime)) -> offerAccept client state objectId mime
        | Some (Rbt.Wayland.WlProtocol.WlDataOfferRequest.Receive(mime, _fd)) ->  // real fd via SCM_RIGHTS, not the payload
            if client.ReceivedFds.Count > 0 then offerReceive client state objectId mime (client.ReceivedFds.Dequeue())
            else printfn "[proto] data_offer.receive missing fd"
        | Some Rbt.Wayland.WlProtocol.WlDataOfferRequest.Finish -> offerFinish client state objectId
        | Some (Rbt.Wayland.WlProtocol.WlDataOfferRequest.SetActions(actions, preferred)) -> offerSetActions client state objectId actions preferred
        | Some Rbt.Wayland.WlProtocol.WlDataOfferRequest.Destroy -> retireObject client objectId
        | None -> ()
    | Some (PrimarySelectionDeviceManager) ->
        match Rbt.Wayland.WlProtocol.decodeZwpPrimarySelectionDeviceManagerV1Request (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.ZwpPrimarySelectionDeviceManagerV1Request.CreateSource id) -> primaryCreateSource client state objectId id
        | Some (Rbt.Wayland.WlProtocol.ZwpPrimarySelectionDeviceManagerV1Request.GetDevice(id, seat)) -> primaryGetDevice client state objectId id seat
        | Some Rbt.Wayland.WlProtocol.ZwpPrimarySelectionDeviceManagerV1Request.Destroy | None -> ()
    | Some (PrimarySelectionDeviceObj _) ->
        match Rbt.Wayland.WlProtocol.decodeZwpPrimarySelectionDeviceV1Request (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.ZwpPrimarySelectionDeviceV1Request.SetSelection(source, _serial)) -> primarySetSelection client state objectId source
        | Some Rbt.Wayland.WlProtocol.ZwpPrimarySelectionDeviceV1Request.Destroy | None -> ()
    | Some (PrimarySelectionSourceObj _) ->
        match Rbt.Wayland.WlProtocol.decodeZwpPrimarySelectionSourceV1Request (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.ZwpPrimarySelectionSourceV1Request.Offer mime) -> primarySourceOffer client state objectId mime
        | Some Rbt.Wayland.WlProtocol.ZwpPrimarySelectionSourceV1Request.Destroy | None -> ()
    | Some (PrimarySelectionOfferObj _) ->
        match Rbt.Wayland.WlProtocol.decodeZwpPrimarySelectionOfferV1Request (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.ZwpPrimarySelectionOfferV1Request.Receive(mime, _fd)) ->  // real fd via SCM_RIGHTS
            if client.ReceivedFds.Count > 0 then primaryOfferReceive client state objectId mime (client.ReceivedFds.Dequeue())
            else printfn "[proto] primary offer.receive missing fd"
        | Some Rbt.Wayland.WlProtocol.ZwpPrimarySelectionOfferV1Request.Destroy | None -> ()
    | Some DataControlManager ->
        match WP.decodeZwlrDataControlManagerV1Request (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (WP.ZwlrDataControlManagerV1Request.CreateDataSource id) -> dcCreateDataSource client state id
        | Some (WP.ZwlrDataControlManagerV1Request.GetDataDevice(id, _seat)) ->
            client.Objects <- client.Objects.Add(id, DataControlDeviceObj)
            sendDcSelectionTo client id state
        | Some WP.ZwlrDataControlManagerV1Request.Destroy | None -> ()
    | Some DataControlDeviceObj ->
        match WP.decodeZwlrDataControlDeviceV1Request (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (WP.ZwlrDataControlDeviceV1Request.SetSelection source) -> dcSetSelection client state source
        | Some (WP.ZwlrDataControlDeviceV1Request.SetPrimarySelection _) -> ()  // primary via data-control: not yet wired
        | Some WP.ZwlrDataControlDeviceV1Request.Destroy -> retireObject client objectId
        | None -> ()
    | Some (DataControlSourceObj source) ->
        match WP.decodeZwlrDataControlSourceV1Request (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (WP.ZwlrDataControlSourceV1Request.Offer mime) -> dcSourceOffer client objectId mime
        | Some WP.ZwlrDataControlSourceV1Request.Destroy -> destroySelectionSource client state source objectId
        | None -> ()
    | Some (DataControlOfferObj _) ->
        match WP.decodeZwlrDataControlOfferV1Request (System.ReadOnlySpan<byte>(payload, off, payload.Length - off)) (int opcode) with
        | Some (WP.ZwlrDataControlOfferV1Request.Receive(mime, _fd)) ->
            if client.ReceivedFds.Count > 0 then dcOfferReceive client state objectId mime (client.ReceivedFds.Dequeue())
            else printfn "[data-control] receive missing fd"
        | Some WP.ZwlrDataControlOfferV1Request.Destroy -> retireObject client objectId
        | None -> ()
    | _ -> ()

/// Register this module's request handling into the compositor. Call once at startup.
let register (state: CompositorState) =
    state.DataDispatch <- dataDispatch
