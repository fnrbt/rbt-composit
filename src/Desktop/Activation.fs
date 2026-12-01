/// Composit.Desktop.Activation
///
/// xdg-activation (xdg_activation_v1): a client requests a focus token, then uses it
/// (possibly handed to another client) to ask the compositor to focus/raise a surface.
/// Like DataExchange, the request logic lives here; Compositor.fs keeps the wire encoder
/// (Events.xdgActivationTokenDone) and the dispatcher, which delegates via
/// CompositorState.ActivationDispatch (set by `register`).
///
/// `activate` defers the actual focus to the main loop via CompositorState.PendingActivation
/// (Program.fs owns setFocus, which is compiled after this module).
module Composit.Desktop.Activation

open Composit.Compositor
open Composit.Compositor.Wire

/// xdg_activation_v1.get_activation_token (opcode 1)
let private getActivationToken (client: Client) (state: CompositorState) objectId payload off =
    let tokenId, _ = readUint32 payload off
    let token = { XdgActivationToken.Id = tokenId; Token = None; Serial = 0u; AppId = None; Surface = None }
    client.Objects <- client.Objects.Add(tokenId, XdgActivationTokenObj token)

/// xdg_activation_token_v1.set_serial (opcode 0)
let private tokenSetSerial (client: Client) (state: CompositorState) objectId payload off =
    let serial, _ = readUint32 payload off
    match client.Objects.TryFind objectId with
    | Some (XdgActivationTokenObj token) -> token.Serial <- serial
    | _ -> ()

/// xdg_activation_token_v1.set_app_id (opcode 1)
let private tokenSetAppId (client: Client) (state: CompositorState) objectId payload off =
    let appId, _ = readString payload off
    match client.Objects.TryFind objectId with
    | Some (XdgActivationTokenObj token) -> token.AppId <- Some appId
    | _ -> ()

/// xdg_activation_token_v1.set_surface (opcode 2)
let private tokenSetSurface (client: Client) (state: CompositorState) objectId payload off =
    let surfaceId, _ = readUint32 payload off
    match client.Objects.TryFind objectId, client.Objects.TryFind surfaceId with
    | Some (XdgActivationTokenObj token), Some (Surface surface) -> token.Surface <- Some surface
    | _ -> ()

/// xdg_activation_token_v1.commit (opcode 3) — issue a token string + done event
let private tokenCommit (client: Client) (state: CompositorState) objectId =
    match client.Objects.TryFind objectId with
    | Some (XdgActivationTokenObj token) ->
        let tokenStr = sprintf "composit-%d-%d" objectId (CompositorState.nextSerial state)
        token.Token <- Some tokenStr
        state.ActivationTokens <- state.ActivationTokens.Add(tokenStr, token)
        client.SendOffset <- Events.xdgActivationTokenDone client.SendBuffer client.SendOffset objectId tokenStr
        printfn "[activation] Generated token: %s" tokenStr
    | _ -> ()

/// xdg_activation_v1.activate (opcode 2): activate(token, surface)
let private activate (client: Client) (state: CompositorState) objectId payload off =
    let tokenStr, off = readString payload off
    let surfaceId, _ = readUint32 payload off
    match state.ActivationTokens.TryFind tokenStr with
    | Some _ ->
        match client.Objects.TryFind surfaceId with
        | Some (Surface targetSurface) ->
            // Defer real focus/raise to the main loop (it owns setFocus).
            printfn "[activation] activate token=%s surface=%d -> pending focus" tokenStr surfaceId
            state.PendingActivation <- Some targetSurface
        | _ -> printfn "[activation] activate: surface %d not found" surfaceId
        state.ActivationTokens <- state.ActivationTokens.Remove(tokenStr)
    | None -> printfn "[activation] activate: unknown token %s" tokenStr

/// Dispatch xdg_activation_v1 / xdg_activation_token_v1 requests.
let private activationDispatch (client: Client) (state: CompositorState) (objectId: uint32) (opcode: uint16) (payload: byte[]) (off: int) =
    match client.Objects.TryFind objectId with
    | Some (XdgActivation) ->
        // xdg_activation_v1: destroy=0, get_activation_token=1, activate=2
        match opcode with
        | 0us -> retireObject client objectId
        | 1us -> getActivationToken client state objectId payload off
        | 2us -> activate client state objectId payload off
        | _ -> printfn "[proto] Unknown xdg_activation_v1 opcode %d" opcode
    | Some (XdgActivationTokenObj _) ->
        // xdg_activation_token_v1: set_serial=0, set_app_id=1, set_surface=2, commit=3, destroy=4
        match opcode with
        | 0us -> tokenSetSerial client state objectId payload off
        | 1us -> tokenSetAppId client state objectId payload off
        | 2us -> tokenSetSurface client state objectId payload off
        | 3us -> tokenCommit client state objectId
        | 4us -> retireObject client objectId
        | _ -> printfn "[proto] Unknown xdg_activation_token_v1 opcode %d" opcode
    | _ -> ()

/// Register this module's request handling. Call once at startup.
let register (state: CompositorState) =
    state.ActivationDispatch <- activationDispatch
