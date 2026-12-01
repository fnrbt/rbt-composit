/// Composit.Desktop.InputMethod
///
/// input-method-v2 (zwp_input_method_v2): the IME-daemon side. The compositor relays
/// between a bound input-method and the focused zwp_text_input_v3:
///   text_input enable+focus  -> input_method.activate + done   (in Compositor.textInputEnable)
///   input_method commit       -> text_input.commit_string/preedit_string + done   (here)
/// Registered via CompositorState.InputMethodDispatch. Requests are decoded by the
/// XML-generated Rbt.Wayland.WlProtocol; text_input events use Compositor's Events encoders.
///
/// MVP: commit_string + preedit relay. Keyboard grab / input popup are accepted but not
/// yet driven (a real IME like fcitx5 also needs key forwarding through the grab).
module Composit.Desktop.InputMethod

open System.Runtime.InteropServices
open Composit.Compositor

module private Native =
    [<DllImport("libc")>]
    extern int close(int fd)

/// Apply an IME's staged commit/preedit to the focused text_input, then clear it.
let private commitToTextInput (state: CompositorState) (im: WlInputMethod) =
    match state.ActiveTextInput with
    | Some ti when ti.Enabled ->
        let owner =
            state.Clients |> List.tryFind (fun c ->
                match c.Objects.TryFind ti.Id with
                | Some (TextInputObj t) -> obj.ReferenceEquals(t, ti)
                | _ -> false)
        match owner with
        | Some tc ->
            let mutable off = tc.SendOffset
            match im.PendingPreedit with
            | Some (text, b, e) -> off <- Events.textInputPreeditString tc.SendBuffer off ti.Id (Some text) b e
            | None -> ()
            match im.PendingCommit with
            | Some text -> off <- Events.textInputCommitString tc.SendBuffer off ti.Id (Some text)
            | None -> ()
            // done.serial must echo the text_input's own commit-request count (ti.Serial),
            // not a fresh value — otherwise the client treats the result as stale and drops it.
            off <- Events.textInputDone tc.SendBuffer off ti.Id ti.Serial
            tc.SendOffset <- off
            printfn "[input-method] commit -> text_input %d (commit=%A preedit=%A)" ti.Id im.PendingCommit (im.PendingPreedit |> Option.map (fun (t,_,_) -> t))
        | None -> ()
    | _ -> printfn "[input-method] commit but no active text_input"
    im.PendingCommit <- None
    im.PendingPreedit <- None

let private inputMethodDispatch (client: Client) (state: CompositorState) (objectId: uint32) (opcode: uint16) (payload: byte[]) (off: int) =
    let span = System.ReadOnlySpan<byte>(payload, off, payload.Length - off)
    match client.Objects.TryFind objectId with
    | Some InputMethodManager ->
        match Rbt.Wayland.WlProtocol.decodeZwpInputMethodManagerV2Request span (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.ZwpInputMethodManagerV2Request.GetInputMethod(seat, imId)) ->
            let im = { WlInputMethod.Id = imId; OwnerClientFd = client.Fd; PendingCommit = None; PendingPreedit = None; GrabId = None }
            client.Objects <- client.Objects.Add(imId, InputMethodObj im)
            match state.ActiveInputMethod with
            | Some _ ->  // one IME per seat already bound: this one is unavailable
                client.SendOffset <- client.SendOffset + Rbt.Wayland.WlProtocol.encodeZwpInputMethodV2Unavailable (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) imId
            | None ->
                state.ActiveInputMethod <- Some im
                printfn "[input-method] get_input_method -> %d (seat=%d)" imId seat
        | Some Rbt.Wayland.WlProtocol.ZwpInputMethodManagerV2Request.Destroy -> retireObject client objectId
        | None -> ()
    | Some (InputMethodObj im) ->
        match Rbt.Wayland.WlProtocol.decodeZwpInputMethodV2Request span (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.ZwpInputMethodV2Request.CommitString text) -> im.PendingCommit <- Some text
        | Some (Rbt.Wayland.WlProtocol.ZwpInputMethodV2Request.SetPreeditString(text, b, e)) -> im.PendingPreedit <- Some(text, b, e)
        | Some (Rbt.Wayland.WlProtocol.ZwpInputMethodV2Request.DeleteSurroundingText _) -> ()  // MVP: not relayed
        | Some (Rbt.Wayland.WlProtocol.ZwpInputMethodV2Request.Commit _serial) -> commitToTextInput state im
        | Some (Rbt.Wayland.WlProtocol.ZwpInputMethodV2Request.GetInputPopupSurface(id, _surface)) -> client.Objects <- client.Objects.Add(id, InputPopupSurfaceObj)
        | Some (Rbt.Wayland.WlProtocol.ZwpInputMethodV2Request.GrabKeyboard kbd) ->
            client.Objects <- client.Objects.Add(kbd, InputMethodKeyboardGrabObj)
            im.GrabId <- Some kbd
            // Send the xkb keymap (+ repeat info) so the IME can interpret keycodes.
            let fd, size = createKeymapFd ()
            if fd >= 0 then
                client.SendOffset <- client.SendOffset + Rbt.Wayland.WlProtocol.encodeZwpInputMethodKeyboardGrabV2Keymap (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) kbd 1u fd size
                client.FdsToSend.Enqueue(fd)
                client.SendOffset <- client.SendOffset + Rbt.Wayland.WlProtocol.encodeZwpInputMethodKeyboardGrabV2RepeatInfo (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) kbd 25 600
            printfn "[input-method] grab_keyboard -> %d" kbd
        | Some Rbt.Wayland.WlProtocol.ZwpInputMethodV2Request.Destroy ->
            retireObject client objectId
            match state.ActiveInputMethod with
            | Some a when obj.ReferenceEquals(a, im) -> state.ActiveInputMethod <- None
            | _ -> ()
        | None -> ()
    | Some InputMethodKeyboardGrabObj when opcode = 0us ->
        match state.ActiveInputMethod with
        | Some im when im.OwnerClientFd = client.Fd && im.GrabId = Some objectId -> im.GrabId <- None
        | _ -> ()
        retireObject client objectId
    | Some InputPopupSurfaceObj when opcode = 0us -> retireObject client objectId
    | Some VirtualKeyboardManager ->
        match Rbt.Wayland.WlProtocol.decodeZwpVirtualKeyboardManagerV1Request span (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.ZwpVirtualKeyboardManagerV1Request.CreateVirtualKeyboard(_seat, id)) ->
            client.Objects <- client.Objects.Add(id, VirtualKeyboardObj)
        | None -> ()
    | Some VirtualKeyboardObj ->
        // injected key/modifier events are queued for the main loop to deliver to the
        // focused surface (we keep our own keymap, so the client's keymap fd is dropped).
        match Rbt.Wayland.WlProtocol.decodeZwpVirtualKeyboardV1Request span (int opcode) with
        | Some (Rbt.Wayland.WlProtocol.ZwpVirtualKeyboardV1Request.Key(time, key, st)) -> state.PendingVirtualInput.Enqueue(VKey(time, key, st = 1u))
        | Some (Rbt.Wayland.WlProtocol.ZwpVirtualKeyboardV1Request.Modifiers(dep, lat, lck, grp)) -> state.PendingVirtualInput.Enqueue(VMods(dep, lat, lck, grp))
        | Some (Rbt.Wayland.WlProtocol.ZwpVirtualKeyboardV1Request.Keymap(_format, _fd, size)) ->
            // keep the client's keymap so the main loop can forward it to the focused
            // surface (lets wtype etc. map their custom keycodes correctly).
            if client.ReceivedFds.Count > 0 then
                let realFd = client.ReceivedFds.Dequeue()
                (match state.VirtualKeymap with Some (old, _) -> Native.close old |> ignore | None -> ())
                state.VirtualKeymap <- Some (realFd, size)
        | Some Rbt.Wayland.WlProtocol.ZwpVirtualKeyboardV1Request.Destroy -> retireObject client objectId
        | None -> ()
    | _ -> ()

let register (state: CompositorState) =
    state.InputMethodDispatch <- inputMethodDispatch
