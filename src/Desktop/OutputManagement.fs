/// The single compositor output exposed through wlr-output-management v1–v2.
module Composit.Desktop.OutputManagement

open Composit.Compositor

module W = Rbt.Wayland.WlProtocol

let private space (client: Client) =
    System.Span<byte>(client.SendBuffer, client.SendOffset, client.SendBuffer.Length - client.SendOffset)

let private newServerId (client: Client) =
    let id = client.NextServerId
    client.NextServerId <- id + 1u
    id

let private advertiseMode (client: Client) (state: CompositorState) headId modeId =
    client.Objects <- client.Objects.Add(modeId, OutputModeObj)
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Mode (space client) headId modeId
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputModeV1Size (space client) modeId state.ScreenWidth state.ScreenHeight
    if state.OutputRefresh > 0 then
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputModeV1Refresh (space client) modeId state.OutputRefresh
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputModeV1Preferred (space client) modeId
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1CurrentMode (space client) headId modeId

let private bind (client: Client) (state: CompositorState) managerId version =
    let headId = newServerId client
    let modeId = newServerId client
    client.Objects <- client.Objects.Add(managerId, OutputManager { HeadId = headId; ModeId = modeId }).Add(headId, OutputHeadObj)
    ensureEventCapacity client 256
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputManagerV1Head (space client) managerId headId
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Name (space client) headId OutputInfo.name
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Description (space client) headId OutputInfo.description
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Enabled (space client) headId 1
    advertiseMode client state headId modeId
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Position (space client) headId 0 0
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Transform (space client) headId 0
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Scale (space client) headId 256
    if version >= 2u then
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Make (space client) headId OutputInfo.make
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Model (space client) headId OutputInfo.model
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputManagerV1Done (space client) managerId state.OutputConfigSerial

let private finishMode (client: Client) modeId =
    client.SendOffset <- client.SendOffset + W.encodeZwlrOutputModeV1Finished (space client) modeId
    retireObject client modeId

let private resize (client: Client) (state: CompositorState) =
    for KeyValue(id, resource) in client.Objects do
        match resource with
        | OutputManager manager ->
            ensureEventCapacity client 80
            finishMode client manager.ModeId
            manager.ModeId <- newServerId client
            advertiseMode client state manager.HeadId manager.ModeId
            client.SendOffset <- client.SendOffset + W.encodeZwlrOutputManagerV1Done (space client) id state.OutputConfigSerial
        | _ -> ()

let private configure (client: Client) (state: CompositorState) configId (config: WlrOutputConfiguration) apply =
    let succeed () =
        ensureEventCapacity client 8
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputConfigurationV1Succeeded (space client) configId
    let fail () =
        ensureEventCapacity client 8
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputConfigurationV1Failed (space client) configId
    config.Used <- true
    if config.Serial <> state.OutputConfigSerial then
        ensureEventCapacity client 8
        client.SendOffset <- client.SendOffset + W.encodeZwlrOutputConfigurationV1Cancelled (space client) configId
    else
        match config.Head with
        | None -> rejectRequest client configId 2u "output head is missing from the configuration"
        | Some DisabledHead -> fail ()
        | Some (EnabledHead head) ->
            let currentSize = state.ScreenWidth, state.ScreenHeight
            let w, h, refresh =
                match head.Mode with
                | Some (CustomMode (w, h, refresh)) -> w, h, refresh
                | _ -> state.ScreenWidth, state.ScreenHeight, state.OutputRefresh
            let size = w, h
            if defaultArg head.Position (0, 0) <> (0, 0) || defaultArg head.Transform 0 <> 0 ||
               defaultArg head.Scale 256 <> 256 || (refresh <> 0 && refresh <> state.OutputRefresh) then
                fail ()
            elif size = currentSize then succeed ()
            elif not state.CanResizeOutput || normalizeOutputSize w h <> size then fail ()
            elif not apply then succeed ()
            elif not (state.ApplyOutputSize size succeed) then fail ()

let private dispatch (client: Client) (state: CompositorState) objectId (opcode: uint16) (payload: byte[]) off =
    let span = System.ReadOnlySpan<byte>(payload, off, payload.Length - off)
    match client.Objects.TryFind objectId with
    | Some (OutputManager manager) ->
        match W.decodeZwlrOutputManagerV1Request span (int opcode) with
        | Some (W.ZwlrOutputManagerV1Request.CreateConfiguration(id, serial)) ->
            if validateNewId client id then
                let config = { Serial = serial; HeadId = manager.HeadId; ModeId = manager.ModeId; Head = None; Used = false }
                client.Objects <- client.Objects.Add(id, OutputConfigurationObj config)
        | Some W.ZwlrOutputManagerV1Request.Stop ->
            ensureEventCapacity client 36
            finishMode client manager.ModeId
            client.SendOffset <- client.SendOffset + W.encodeZwlrOutputHeadV1Finished (space client) manager.HeadId
            retireObject client manager.HeadId
            client.SendOffset <- client.SendOffset + W.encodeZwlrOutputManagerV1Finished (space client) objectId
            retireObject client objectId
        | None -> rejectRequest client objectId 1u "invalid zwlr_output_manager_v1 request"
    | Some (OutputConfigurationObj config) ->
        match W.decodeZwlrOutputConfigurationV1Request span (int opcode) with
        | Some W.ZwlrOutputConfigurationV1Request.Destroy ->
            match config.Head with
            | Some (EnabledHead head) -> retireObject client head.Id
            | _ -> ()
            retireObject client objectId
        | _ when config.Used -> rejectRequest client objectId 3u "output configuration has already been used"
        | Some (W.ZwlrOutputConfigurationV1Request.EnableHead (id, head)) ->
            if head <> config.HeadId then rejectRequest client objectId 0u "head belongs to another output manager"
            elif config.Head.IsSome then rejectRequest client objectId 1u "output head is already configured"
            elif validateNewId client id then
                let head = { Id = id; ConfigId = objectId; Mode = None; Position = None; Transform = None; Scale = None }
                config.Head <- Some (EnabledHead head)
                client.Objects <- client.Objects.Add(id, OutputConfigHeadObj head)
        | Some (W.ZwlrOutputConfigurationV1Request.DisableHead head) ->
            if head <> config.HeadId then rejectRequest client objectId 0u "head belongs to another output manager"
            elif config.Head.IsSome then rejectRequest client objectId 1u "output head is already configured"
            else config.Head <- Some DisabledHead
        | Some W.ZwlrOutputConfigurationV1Request.Test -> configure client state objectId config false
        | Some W.ZwlrOutputConfigurationV1Request.Apply -> configure client state objectId config true
        | None -> rejectRequest client objectId 1u "invalid zwlr_output_configuration_v1 request"
    | Some (OutputConfigHeadObj head) ->
        match client.Objects.TryFind head.ConfigId with
        | Some (OutputConfigurationObj config) when config.Used ->
            rejectRequest client head.ConfigId 3u "output configuration has already been used"
        | Some (OutputConfigurationObj config) ->
            let duplicate () = rejectRequest client objectId 1u "output head property is already set"
            match W.decodeZwlrOutputConfigurationHeadV1Request span (int opcode) with
            | Some (W.ZwlrOutputConfigurationHeadV1Request.SetMode mode) ->
                if head.Mode.IsSome then duplicate ()
                elif config.Serial = state.OutputConfigSerial && mode <> config.ModeId then
                    rejectRequest client objectId 2u "mode does not belong to this output head"
                else head.Mode <- Some (AdvertisedMode mode)
            | Some (W.ZwlrOutputConfigurationHeadV1Request.SetCustomMode(w, h, refresh)) ->
                if head.Mode.IsSome then duplicate ()
                elif w <= 0 || h <= 0 || refresh < 0 then rejectRequest client objectId 3u "invalid custom output mode"
                else head.Mode <- Some (CustomMode(w, h, refresh))
            | Some (W.ZwlrOutputConfigurationHeadV1Request.SetPosition(x, y)) ->
                if head.Position.IsSome then duplicate ()
                else head.Position <- Some(x, y)
            | Some (W.ZwlrOutputConfigurationHeadV1Request.SetTransform transform) ->
                if head.Transform.IsSome then duplicate ()
                elif transform < 0 || transform > 7 then rejectRequest client objectId 4u "invalid output transform"
                else head.Transform <- Some transform
            | Some (W.ZwlrOutputConfigurationHeadV1Request.SetScale scale) ->
                if head.Scale.IsSome then duplicate ()
                elif scale <= 0 then rejectRequest client objectId 5u "output scale must be positive"
                else head.Scale <- Some scale
            | None -> rejectRequest client objectId 1u "invalid zwlr_output_configuration_head_v1 request"
        | _ -> ()
    | _ -> ()

let register (state: CompositorState) =
    state.OutputMgmtDispatch <- dispatch
    state.OutputMgmtBind <- bind
    state.OutputMgmtResize <- resize
