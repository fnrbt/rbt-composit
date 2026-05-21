/// Composit.Desktop.OutputManagement
///
/// wlr-output-management (zwlr_output_manager_v1): lets clients (wlr-randr, kanshi)
/// enumerate the output(s) and request configuration. composit has a single virtual
/// (streaming) output, so this advertises that one head + its current mode on bind.
/// Configuration apply (resolution change) is not yet wired to the render/stream pipeline,
/// so apply is answered with `cancelled`; enumeration (the common case) works fully.
module Composit.Desktop.OutputManagement

open Composit.Compositor

module W = Composit.WlProtocol

let private mgrId (client: Client) =
    client.Objects |> Map.toSeq |> Seq.tryPick (fun (id, o) -> match o with OutputManager -> Some id | _ -> None)

/// Emit the head + its mode + done to a freshly-bound manager (server-allocated ids).
let private syncOutputs (client: Client) (state: CompositorState) =
    match mgrId client with
    | None -> ()
    | Some managerId ->
        let buf = client.SendBuffer
        let newId () = let i = client.NextServerId in client.NextServerId <- client.NextServerId + 1u; i
        let w, h = state.ScreenWidth, state.ScreenHeight
        let headId = newId ()
        client.Objects <- client.Objects.Add(headId, OutputHeadObj)
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputManagerV1Head (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) managerId headId
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Name (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId "WL-1"
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Description (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId "Composit virtual output"
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1PhysicalSize (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId 0 0
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Enabled (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId 1
        let modeId = newId ()
        client.Objects <- client.Objects.Add(modeId, OutputModeObj)
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Mode (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId modeId
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputModeV1Size (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) modeId w h
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputModeV1Refresh (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) modeId 60000
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputModeV1Preferred (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) modeId
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1CurrentMode (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId modeId
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Position (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId 0 0
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Transform (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId 0
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Scale (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId (1 <<< 8)  // wl_fixed 1.0
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Make (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId "Composit"
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Model (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) headId "Virtual"
        state.OutputConfigSerial <- state.OutputConfigSerial + 1u
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputManagerV1Done (System.Span<byte>(buf, client.SendOffset, buf.Length - client.SendOffset)) managerId state.OutputConfigSerial

let private dispatch (client: Client) (state: CompositorState) (objectId: uint32) (opcode: uint16) (payload: byte[]) (off: int) =
    let span = System.ReadOnlySpan<byte>(payload, off, payload.Length - off)
    match client.Objects.TryFind objectId with
    | Some OutputManager ->
        match W.decodeZwlrOutputManagerV1Request span (int opcode) with
        | Some (W.ZwlrOutputManagerV1Request.CreateConfiguration(id, _serial)) ->
            client.Objects <- client.Objects.Add(id, OutputConfigurationObj)
        | Some W.ZwlrOutputManagerV1Request.Stop ->
            client.SendOffset <- client.SendOffset + W.encodeZwlrOutputManagerV1Finished (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) objectId
            client.Objects <- client.Objects.Remove(objectId)
        | None -> ()
    | Some OutputConfigurationObj ->
        match W.decodeZwlrOutputConfigurationV1Request span (int opcode) with
        | Some (W.ZwlrOutputConfigurationV1Request.EnableHead(id, _head)) ->
            client.Objects <- client.Objects.Add(id, OutputConfigHeadObj)
        | Some W.ZwlrOutputConfigurationV1Request.Test ->
            client.SendOffset <- client.SendOffset + W.encodeZwlrOutputConfigurationV1Succeeded (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) objectId
        | Some W.ZwlrOutputConfigurationV1Request.Apply ->
            // resolution change isn't wired to the render/stream pipeline yet (cancelled).
            //
            // DESIGN (TODO — dynamic output resize; see also the WS/stream viewer path):
            //   A "resize core" should: realloc the framebuffer, recreate the NVENC session
            //   at the new dimensions (resolution change generally needs session recreate,
            //   not nvEncReconfigureEncoder), emit wl_output.mode + xdg_toplevel.configure so
            //   apps relayout, and re-emit our head/mode here. Both this `apply` and the
            //   streaming viewer would call that one core.
            //
            //   Viewer-driven resize (the main use) decouples LOGICAL size from VIDEO
            //   dimensions, gated by a client "scale mode" toggle:
            //     * scale mode ON  -> desktop stays native; the viewer just scales the
            //                         native-size video to its window (CSS/canvas). No
            //                         server resize, no new stream.
            //     * scale mode OFF -> on a debounce (~200-400ms after the user stops
            //                         dragging), the viewer sends its target size over the
            //                         stream control channel; the resize core runs, NVENC
            //                         emits a fresh SPS/PPS+IDR (the wire framing already
            //                         allows a mid-stream resolution swap), and the web
            //                         client flush()es + reconfigure()s its WebCodecs decoder
            //                         on the new SPS and resizes its canvas. One clean swap,
            //                         not per-frame churn.
            client.SendOffset <- client.SendOffset + W.encodeZwlrOutputConfigurationV1Cancelled (System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)) objectId
        | Some (W.ZwlrOutputConfigurationV1Request.DisableHead _)
        | Some W.ZwlrOutputConfigurationV1Request.Destroy
        | None -> ()
    | Some OutputConfigHeadObj -> ()   // set_mode/set_custom_mode/… accepted, not yet applied
    | Some OutputHeadObj | Some OutputModeObj -> client.Objects <- client.Objects.Remove(objectId)  // release/destroy
    | _ -> ()

let register (state: CompositorState) =
    state.OutputMgmtDispatch <- dispatch
    state.OutputMgmtSync <- syncOutputs
